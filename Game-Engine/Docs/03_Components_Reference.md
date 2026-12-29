# Game Engine — Components Reference

Every component inherits from `Behavior` and attaches to a `GameObject`. Properties marked `[Persist]` are saved with the scene. Components can declare dependencies with `[Require(typeof(OtherComponent))]` to auto-add required sibling components.

A component's `IsActiveAndEnabled` property is `true` only when both its own `Enabled` flag and the owning GameObject's `IsActiveInHierarchy` are `true`. All engine systems (game loop, rendering, physics queries, scene queries) use `IsActiveAndEnabled` to skip components on disabled GameObjects. Disabling a GameObject effectively silences all its components without changing their individual `Enabled` flags.

The engine includes **37+ built-in component types** organized by category below.

### Component Categories

Components are assigned to categories using the `[ComponentCategory("Name")]` attribute. The Inspector's **+ Add Component** button opens a hierarchical popup menu where each category is a submenu. Components without the attribute default to the **Misc** category.

| Category | Components | Directory |
|----------|-----------|-----------|
| **Rendering** | Camera, Light, MeshFilter, MeshRenderer, MeshLodGroup, ReflectionProbe, SkinnedMeshRenderer | `Core/Component/Rendering/` (MeshLodGroup lives in `Core/Component/`) |
| **Physics** | Collider, BoxCollider, CapsuleCollider, MeshCollider, PlanetCollider, CharacterController, PlayerMovement, Rigidbody, RigidbodyPlayer, TriggerVolume | `Core/Component/Physics/` |
| **Animation** | Animator, IKConstraint | `Core/Component/Animation/` |
| **Audio** | AudioSource, AudioListener, ReverbZone | `Core/Component/Audio/` |
| **Effects** | Decal, ParticleEmitter, PostProcessVolume | `Core/Component/Effects/` |
| **Environment** | Skybox, Terrain, TerrainStreamer, PlanetTerrain, PlanetAtmosphere, PlanetVegetationSystem, PlanetWeatherController, PlanetLifeStreaming, PlanetFloraSpawner, PlanetScatterRenderer, PlanetFaunaTableBehavior, PlanetVeinDeposit, Asteroid, AsteroidField, PlanetAmbientAudio, VegetationClearZone, LandmarkSolid, Tree, TreeTrunk, TreeLOD, VegetationPainter, Water | `Core/Component/Environment/` |
| **Gameplay** | PlanetPlayerSpawner, PlanetTool | `Core/Component/Gameplay/` (PlanetTool ships in Standard Assets) |
| **Navigation** | NavMeshAgent, NavMeshObstacle, OffMeshLink | `Core/Component/Navigation/` |
| **Networking** | NetworkIdentity, NetworkTransform, NetworkAnimator, NetworkSyncVars | `Core/Component/Networking/` |
| **2D** | Camera2D, SpriteRenderer, SpriteAnimator, Tilemap, BoxCollider2D, CircleCollider2D, CapsuleCollider2D, PolygonCollider2D, EdgeCollider2D, Rigidbody2D, PhysicsMaterial2D, DistanceJoint2D, HingeJoint2D, SpringJoint2D, FixedJoint2D | `Core/Component/2D/` |
| **UI** | Canvas, RectTransform, UIElement, UIText, UIImage, UIButton, UIPanel, UISlider, UIToggle, UIInputField, UIProgressBar, UILayoutGroup, UIGridLayoutGroup, UIContentSizeFitter, UIScrollView, UIDropdown | `Core/Component/UI/` |
| **AI** | BehaviorTreeRunner | `Core/AI/` |
| **Dialogue** | DialogueRunner | `Core/Dialogue/` |
| **Timeline** | TimelinePlayer | `Core/Timeline/` |

Custom script components compiled from `Assets/` or `Packages/` appear in a separate **Scripts** submenu.

---

## Transform

**Always present** on every GameObject. Cannot be removed or disabled.

| Property   | Type      | Default     | Description                          |
|------------|-----------|-------------|--------------------------------------|
| `Position` | `Vector3` | `(0, 0, 0)` | Local position relative to parent   |
| `Rotation` | `Vector3` | `(0, 0, 0)` | Local Euler rotation in degrees     |
| `Scale`    | `Vector3` | `(1, 1, 1)` | Local scale factor per axis         |

**Implementation details:**
- Property changes automatically trigger `SceneService.NotifyChanged()` to refresh all views
- Each `Vector3` sub-property (X, Y, Z) fires individual change notifications for fine-grained UI binding
- The `Enabled` property always returns `true` and the setter is ignored
- Children inherit parent transforms for hierarchical positioning
- **World API:** `WorldPosition`, `WorldRotation`, `LossyScale`, `LocalPosition`/`LocalRotation`/`LocalScale`, the cached `LocalToWorldMatrix`/`WorldToLocalMatrix`, `Forward`/`Right`/`Up`, `TransformPoint`/`InverseTransformPoint` (plus the Direction and Vector variants), `LookAt`, `Translate`, `Rotate`, `RotateAround`, `SetPositionAndRotation`. See [06 — Scripting API](06_Scripting_And_Extensibility.md#scripting-api--components-objects-transforms-math)
- **Planet standing:** `SetRotationQuaternion` / `SetExplicitRotationMatrix` store an explicit orientation when Euler angles cannot represent feet-toward-center alignment. `GetRotationQuaternion()` prefers that value over Euler-derived rotation for the world matrix.

---

## GameObject identity

Each scene object has a **`Name`**, **`Enabled`** flag, **`Tag`** (string, default `Untagged`), and **`Layer`** (integer **0–31**). `Tag` and `Layer` are serialized in `.scene` JSON when not at their defaults and appear under the Inspector **Object** section. Layers use named entries and a collision matrix via **`PhysicsLayers`** (Settings → Physics Layers); they filter **`TriggerVolume`**, raycasts, and body contacts.

---

## Camera

Defines a viewpoint for rendering. The Game View uses the first enabled Camera found in the scene (or the one marked `IsMain`).

| Property       | Type           | Default       | Description                                   |
|----------------|----------------|---------------|-----------------------------------------------|
| `Projection`   | `Projection`   | `Perspective` | Projection mode: `Perspective` or `Orthographic` |
| `FieldOfView`  | `float`        | `60`          | Vertical FOV in degrees (clamped 1-179)       |
| `OrthoSize`    | `float`        | `12`          | Orthographic half-height in world units       |
| `Near`         | `float`        | `0.1`         | Near clipping plane distance (min: 0.0001)    |
| `Far`          | `float`        | `1000`        | Far clipping plane distance (min: Near+0.001) |
| `ViewportX`    | `float`        | `0`           | Normalized viewport left edge (0-1)           |
| `ViewportY`    | `float`        | `0`           | Normalized viewport top edge (0-1)            |
| `ViewportW`    | `float`        | `1`           | Normalized viewport width (0-1)               |
| `ViewportH`    | `float`        | `1`           | Normalized viewport height (0-1)              |
| `Clear`        | `ClearFlags`   | `Skybox`      | What to clear: `Skybox`, `SolidColor`, `DepthOnly`, `Nothing` |
| `Background`   | `Color`        | `#202020`     | Background color when Clear is `SolidColor`   |
| `IsMain`       | `bool`         | `false`       | Marks this as the primary game camera          |
| `WorldUp`      | `Vector3`      | `(0, 1, 0)`   | Runtime up-vector used by `GetViewMatrix()` for planet-aware horizon alignment |

**Methods:**
- `GetViewMatrix()` — computes the view matrix from the Transform's position and rotation
- `GetProjectionMatrix(float aspect)` — computes perspective or orthographic projection matrix
- Registers with `CameraService` on enable, unregisters on disable

---

## Light

Illuminates the scene. Supports directional, point, and spot light types.

| Property       | Type        | Default        | Description                              |
|----------------|-------------|----------------|------------------------------------------|
| `Type`         | `LightType` | `Directional`  | Light type: `Directional`, `Point`, `Spot` |
| `Intensity`    | `float`     | `1.0`          | Brightness multiplier                     |
| `Range`        | `float`     | `10`           | Point/Spot light falloff range (world units) |
| `InnerAngle`   | `float`     | `25`           | Spot light inner cone angle (degrees)     |
| `OuterAngle`   | `float`     | `35`           | Spot light outer cone angle (degrees)     |
| `Color`        | `Color`     | `White`        | Light color tint                          |
| `CastShadows`  | `bool`      | `true`         | Whether this light casts shadows (main light: off skips the shadow pass) |
| `ShadowResolution` | `int`   | `2048`         | Shadow map size per cascade, clamped to the project Quality Settings cap (256–4096) |
| `CascadeCount` | `int`       | `4`            | CSM cascades (1–4, clamped to Quality Settings *Max cascades*) |
| `CascadeSplitLambda` | `float` | —            | Cascade split blend: 0 = uniform, 1 = logarithmic |
| `ShadowBias`   | `float`     | `0.05`         | Point/spot shadow depth bias (world units) |
| `ShadowStrength` | `float`   | `1`            | Point/spot shadow darkness (0 = no shadow, 1 = full) |

Point and spot lights with `CastShadows` render into the per-view local shadow atlas (spot = 1 tile, point = 6 tiles) within the project's `LocalShadowBudget`; the closest / brightest lights win. Up to 8 point/spot lights affect each object in the forward path.

Only the **main light** (first enabled directional light, `Light.FindMainLight()`) owns shadow maps; its shadow fields take effect immediately and maps are rebuilt only when resolution or cascade count changes.

**Static registry:** All enabled lights are tracked in `Light.AllLights` (initial capacity: 16).

**Methods:**
- `GetWorldDirection()` — computes world-space direction from Transform rotation
- `GetWorldPosition()` — returns world-space position (accumulates parent transforms — child lights on moving objects follow correctly)
- `GetColorRGB()` — returns normalized RGB multiplied by intensity

**Directional lights** use the Transform's forward direction and cast shadows via a 4-cascade texel-snapped `CascadedShadowMap` (CSM, up to 160 world units with 10% cascade-border blend and PCF) on desktop Editor & `Engine.Player`, or a **2-cascade** CSM (host default 384² per map, `MaxShadowDistance` 120) on Xbox UWP, with single-map fallback when CSM is unavailable.

**Point lights** illuminate a sphere of influence defined by `Range`.

**Spot lights** project a cone of light defined by `InnerAngle` (full intensity) and `OuterAngle` (falloff to zero).

---

## MeshFilter

Holds a reference to mesh geometry data. Paired with `MeshRenderer` for rendering.

| Property         | Type     | Default | Description                               |
|------------------|----------|---------|-------------------------------------------|
| `Mesh`           | `Mesh`   | `null`  | Runtime mesh data (vertices, normals, UVs, triangles) |
| `ModelPath`      | `string` | `""`    | Project-relative path to the source 3D model file |
| `ModelPartIndex` | `string` | `""`    | Which part of a multi-mesh model (0, 1, 2...) |
| `SourceNodeName` | `string` | `""`    | Original FBX/Assimp node name at import (not saved in scenes). Planet vegetation uses this to separate trunk vs foliage meshes when the GameObject was collapsed to a single renderer |
| `TargetPaths`    | `List<string>` | — | Target paths for mesh references       |

When a Behavior with `[Require(typeof(MeshFilter))]` is added, a default cube mesh is created if `Mesh` is null.

---

## MeshRenderer

Controls how a mesh is rendered. References materials and configures rendering state.

| Property          | Type           | Default  | Description                               |
|-------------------|----------------|----------|-------------------------------------------|
| `Color`           | `Color`        | `White`  | Tint color (multiplied with material)     |
| `Material`        | `Material`     | Default  | Primary surface material (PBR properties + textures) |
| `MaterialPaths`   | `List<string>` | `[]`     | Project-relative paths to `.material` files |
| `Wireframe`       | `bool`         | `false`  | Render as wireframe lines only            |
| `LineWidth`       | `double`       | `1.0`    | Wireframe line width                       |
| `CastShadows`     | `bool`         | `true`   | Whether this mesh casts shadows            |
| `ReceiveShadows`  | `bool`         | `true`   | When off, shadow maps never darken this mesh (forward, deferred, custom surface shaders, instanced batches); it still casts if `CastShadows` is on |
| `DoubleSided`     | `bool`         | `false`  | Disable backface culling (render both sides) |
| `InvertFrontFace` | `bool`         | `false`  | Swap front/back face winding order        |

**Runtime properties:**
- `ResolvedMaterials` — runtime cache of loaded `Material` objects from `MaterialPaths`

**Methods:**
- `OnEnable()` — resolves materials from paths
- `ResolveMaterials()` — loads `.material` files using `ProjectService`
- `TryLoadRuntimeMaterial(path)` — loads a material asset or simple JSON format
- `DefaultMaterial()` — creates a default unlit white material

**Material resolution** supports both the full asset pipeline format and a simpler JSON format for compatibility.

---

## MeshLodGroup

Distance-based mesh LOD switcher for static meshes. Attach to the same GameObject as `MeshFilter` and `MeshRenderer`. Uses world-space position (`SceneGraphUtil.AccumulateWorld`) for accurate distances on nested hierarchy objects.

| Property       | Type    | Default | Description                                                                                 |
|----------------|---------|---------|---------------------------------------------------------------------------------------------|
| `Lod0`         | `Mesh?` | `null`  | Highest-detail mesh (if null, captures the initial `MeshFilter.Mesh`)                       |
| `Lod1`         | `Mesh?` | `null`  | Medium-detail mesh used beyond `Lod1Distance`                                               |
| `Lod2`         | `Mesh?` | `null`  | Low-detail mesh used beyond `Lod2Distance`                                                  |
| `Lod3`         | `Mesh?` | `null`  | Lowest-detail mesh used beyond `Lod3Distance`                                               |
| `Lod1Distance` | `float` | `20`    | World-unit threshold for LOD 1                                                              |
| `Lod2Distance` | `float` | `45`    | World-unit threshold for LOD 2                                                              |
| `Lod3Distance` | `float` | `90`    | World-unit threshold for LOD 3                                                              |
| `Hysteresis`   | `float` | `0.1`   | Fractional deadband around thresholds (±10% default) to prevent boundary popping; `<= 0` disables |

**Runtime properties:**
- `CurrentLodLevel` — active LOD slot (`0`–`3`)

**Methods:**
- `UpdateLOD(cameraPos)` — computes world-space distance and swaps `MeshFilter.Mesh` with hysteresis (`threshold * (1 + Hysteresis)` when switching coarser, `threshold * (1 - Hysteresis)` when switching finer)

---

## SkinnedMeshRenderer

GPU-accelerated bone skinning for skeletal animation. Replaces `MeshRenderer` for animated meshes.

| Property | Description |
|----------|-------------|
| Bone matrices | Computed per-frame from `Animator` bone transforms |
| Skeleton | Recovered from `Mesh` bone data |

**Implementation details:**
- Uses a skinned vertex layout: 64 bytes per vertex (Position + Normal + UV + BoneIndices + BoneWeights)
- Bone matrices are uploaded as uniform arrays to the GPU shader
- Integrates with the `Animator` component for pose computation
- Falls back to static rendering when no animation is active

---

## ReflectionProbe

Box-style reflection probe: a **runtime 6-face cubemap** (RGBA16F HDR by default, RGBA8 fallback) with GPU mipmaps, captured by `SceneRenderer.CaptureReflectionProbes` (1 probe/frame budget, reusable FBO/RBO, feedback-safe capture). Used for roughness-based specular IBL in both **Deferred** (`DeferredLighting.frag.glsl`) and **Forward** (`Standard.frag.glsl`) PBR lighting, falling back to `ProceduralSkyIBL` when no probe is active.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Resolution` | `int` | `128` | Cubemap face size (clamped 16–512, power-of-two recommended) |
| `Intensity` | `float` | `0.35` | Specular IBL weight |
| `Mode` | `ProbeRefreshMode` | `Baked` | `Baked` (capture when needed) or `Realtime` (periodic refresh) |
| `RealtimeRefreshFrames` | `int` | `60` | Frames between realtime refreshes |
| `BoxSize` | `Vector3` | `(20,20,20)` | Influence / projection box size (world units, scaled by the transform) |
| `BoxOffset` | `Vector3` | `(0,0,0)` | Box center offset from the probe |
| `BoxProjection` | `bool` | `false` | Parallax-correct reflections against the box (good for rooms) |
| `BlendDistance` | `float` | `2` | Fade distance outside the box used when blending with the next-best probe |
| `Hdr` | `bool` | `true` | Capture in RGBA16F linear HDR (brighter, unclipped highlights); off = legacy RGBA8 |

Each shaded point blends the two best probes (`GetBestTwoForPosition`); the second weight comes from `BlendWeight` (inside the box = 1, fading to 0 over `BlendDistance`).

**Runtime (not persisted):** `GPUTexture? GpuCubemap` — created by `EnsureGpuResources(GL)` when the view initializes probe GPU resources. The Inspector shows **status text** and **Request recapture** (`NeedsCapture`), not a file texture picker.

---

## Material

Not a component but defines surface properties used by `MeshRenderer`. Uses a physically-based rendering (PBR) model.

| Property       | Type       | Default         | Description                               |
|----------------|------------|-----------------|-------------------------------------------|
| `BaseColor`    | `Color`    | `White (1,1,1,1)` | Base albedo color (RGBA)               |
| `Metallic`     | `float`    | `0.0`           | 0 = dielectric, 1 = full metal           |
| `Roughness`    | `float`    | `0.5`           | 0 = mirror smooth, 1 = fully rough       |
| `Transparent`  | `bool`     | `false`         | Enable alpha blending                     |
| `AlphaCutoff`  | `float`    | `0.5`           | Pixels below this alpha are discarded     |
| `Textures`     | `List`     | `[]`            | Texture slots with usage assignments      |

### Texture Slots
Each texture slot has:
- **Texture** — the loaded `Texture2D` image data
- **Usage** — `Albedo`, `Normal`, `Metallic`, `Roughness`, `Occlusion`, `Emission`, `Opacity`, `Height`
- **SourcePath** — project-relative path to the image file

See the Materials and Textures document for full details.

---

## Colliders

All colliders inherit from a `Collider` base class and provide `GetWorldAABB()` for broad-phase collision detection. Physics queries (`Physics.Raycast`, casts, overlaps) test the real shapes; see [Physics and Collision — CollisionWorld](07_Physics_And_Collision.md#collisionworld).

### Collider (base)

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `IsTrigger` | `bool` | `false` | When **true**, the shape does not apply contact resolution; overlaps are reported as **trigger** events only. Editable in the Inspector for all collider types. See [Physics and Collision — Triggers and TriggerVolume](07_Physics_And_Collision.md#triggers-and-triggervolume). |

**Methods:**
- `ClosestPoint(worldPoint)` — nearest point on the collider (the point itself when inside a box/sphere/capsule; nearest surface point for meshes; AABB clamp for other types)
- `AnyOverlap(out other)` — first other collider touching this one (exact for box/sphere/capsule)

### BoxCollider
Oriented box collision shape: local `Center`/`Size`, rotated and scaled with the GameObject.

| Property | Type      | Default     | Description                    |
|----------|-----------|-------------|--------------------------------|
| `Center` | `Vector3` | `(0, 0, 0)` | Offset from the Transform origin |
| `Size`   | `Vector3` | `(1, 1, 1)` | Box dimensions (width, height, depth) |

**Methods:**
- `GetWorldBox()` — world-space `OrientedBox` (centre, half extents = `Size * 0.5 * LossyScale`, axes from `WorldRotation`)
- `GetWorldAABB()` — world AABB enclosing the oriented box (allocation-free)
- `ClosestPoint(worldPoint)` — closest point on/in the oriented box

**Use cases:** Walls, floors, crates, doors, platforms, triggers.

### SphereCollider
Sphere collision shape.

| Property | Type      | Default     | Description                    |
|----------|-----------|-------------|--------------------------------|
| `Center` | `Vector3` | `(0, 0, 0)` | Offset from the Transform origin |
| `Radius` | `float`   | `0.5`       | Local radius; world radius = `Radius` × largest absolute `LossyScale` axis |

**Methods:**
- `GetWorldSphere(out center, out radius)` — world-space centre and radius
- `GetWorldAABB()` / `ClosestPoint(worldPoint)`

**Use cases:** Balls, pickups, projectiles, round trigger zones.

### CapsuleCollider
Capsule shape (cylinder with hemispherical caps), primarily used for character controllers.

| Property    | Type      | Default     | Description                    |
|-------------|-----------|-------------|--------------------------------|
| `Center`    | `Vector3` | `(0, 1, 0)` | Offset from Transform          |
| `Radius`    | `float`   | `0.4`       | Capsule radius (min: 0.0001)   |
| `Height`    | `float`   | `2.0`       | Total height including caps (clamped to >= 2*Radius) |
| `Direction` | `Axis`    | `Y`         | Up axis: `X`, `Y`, or `Z`     |

**Methods:**
- `GetLocalCapsule(out a, out b, out r)` — returns the two capsule endpoints and clamped radius
- `GetWorldAABB()` — computes world AABB with non-uniform scale support
- `GetWorldCapsule(out a, out b, out radius)` — world segment and radius
- `ClosestPoint(worldPoint)` — closest point on/in the capsule

**Use cases:** Player characters, NPCs, cylindrical objects.

### MeshCollider
Uses mesh geometry for precise triangle-based collision detection.

| Property              | Type           | Default | Description                              |
|-----------------------|----------------|---------|------------------------------------------|
| `TargetPaths`         | `List<string>` | `[]`    | Scene paths to target MeshFilters (`"path#mf:ordinal"` format) |
| `BindToTargetTransform` | `bool`       | `true`  | Use target's world transform for collision |
| `Mesh`                | `Mesh`         | `null`  | Manual override collision mesh            |

**Methods:**
- `AddTarget(MeshFilter)` / `RemoveTarget(MeshFilter)` / `ClearTargets()` — manage collision targets
- `EnumerateTargetMeshesWorld()` — yields `(Mesh, Matrix4x4)` pairs for all target meshes in world space
- `GetWorldAABB()` — computes union AABB of all target meshes

**Fallback behavior:** If no targets are specified, uses all `MeshFilter` components on the same GameObject.

**Use cases:** Complex static geometry (buildings, terrain, irregular shapes).

### PlanetCollider
Planet-specific collider shell used for broad-phase queries and debug visualization.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `RadiusOverride` | `float` | `0` | Optional forced radius; when 0, radius comes from attached `PlanetTerrain` config |

**Runtime properties:**
- `MaxRadius` — base radius plus max biome amplitude (or `RadiusOverride`)
- `BaseRadius` — planet base radius without biome displacement
- `EffectiveRadius` — compatibility alias for `MaxRadius`
- `WorldCenter` — center from the planet GameObject world transform

**Behavior:**
- Provides world AABB for broad-phase collision systems
- Actual surface-conforming collision uses `PlanetTerrain.Spherecast` / `RaycastDensity` (cave-aware). `SampleSurfaceRadius` is outermost crust for water, orbit, gizmos, and vegetation radial estimates. **Rendered** transvoxel meshes can sit slightly in/out versus that outer sample at a given direction (LOD, isosurface), so vegetation aligned to `SampleSurfaceRadius` may look a hair floated or sunk vs the **visible** rock—not a `PlanetCollider` “wrong radius” bug.
- Gizmo drawing uses base/max radii to show inner/outer collision shell bounds

---

## CharacterController

Physics-based character movement controller with gravity, ground detection, slope limiting, step climbing, coyote time, and continuous collision detection. Does **not** use rigid body dynamics — uses sweep-and-slide collision resolution instead.

| Property             | Type    | Default | Description                             |
|----------------------|---------|---------|-----------------------------------------|
| `UseGravity`         | `bool`  | `true`  | Apply gravity to vertical velocity      |
| `Gravity`            | `float` | `9.81`  | Gravity acceleration (m/s²)             |
| `JumpHeight`         | `float` | `1.2`   | Jump height in meters                   |
| `StepUpMax`          | `float` | `0.5`   | Maximum step height to auto-climb       |
| `GroundSnapDistance`  | `float` | `0.7`   | Distance to snap character to ground    |
| `WallPush`           | `float` | `0`     | Force to push away from walls           |
| `MaxSlopeAngleDeg`   | `float` | `55`    | Maximum walkable slope angle (degrees)  |
| `CoyoteTimeSeconds`  | `float` | `0.12`  | Grace period after leaving ground to still allow jumping |
| `FallbackCapsuleRadius` | `float` | `0.35` | Capsule radius if no CapsuleCollider   |
| `FallbackCapsuleHeight` | `float` | `1.8` | Capsule height if no CapsuleCollider   |
| `UnstickIgnoreHuge`  | `bool`  | `true`  | Ignore oversized colliders during unstick |
| `UnstickMaxExtent`   | `float` | `5`     | Max collider extent for unstick checks  |
| `UnstickSkipIfInside`| `bool`  | `true`  | Skip unstick if fully inside a collider |
| `PushForce`          | `float` | `3.0`   | Force applied to pushed Rigidbody objects |

**Read-only runtime properties:**
- `IsGrounded` — whether the character is touching the ground
- `GroundNormal` — the surface normal of the ground beneath
- `VerticalVelocity` — current vertical velocity (positive = up)
- `CapsuleRadius` / `CapsuleHalfCylinder` — resolved capsule dimensions

**Events:**
- `OnTriggerEnter(Collider)` — fired when entering a trigger volume
- `OnTriggerStay(Collider)` — fired each frame while inside a trigger
- `OnTriggerExit(Collider)` — fired when leaving a trigger volume

**Behavior callbacks:** The engine also dispatches **`OnTriggerEnter` / `OnTriggerStay` / `OnTriggerExit`** virtuals on **every** enabled `Behavior` on **both** the character and the trigger GameObject (`TriggerDispatcher`). Prefer overriding those on scripts for gameplay; the C# **events** above remain for convenience.

**Core method: `Simulate(Vector3 desiredHorizontalDelta, bool jump)`**

Called from `FixedUpdate`. Performs the full physics simulation step:
1. Apply gravity to vertical velocity
2. Ground detection using a 5-sample ring probe (5 rays at `CapsuleRadius * 0.6f` around the center)
3. Ceiling detection via upward raycast
4. Jump initiation with coyote time grace period
5. Continuous collision detection (`CCD_AdvanceAndSlide`) with up to 4 iterations
6. Horizontal AABB unstick to resolve penetrations
7. Wall detection via forward raycast
8. Rigidbody push (applies `PushForce` to touched `Rigidbody` components)
9. Trigger volume detection (`OnTriggerEnter/Stay/Exit`)

**Constants:**
- Ground probe ring radius: `CapsuleRadius * 0.6f` (minimum `0.05f`)
- Ray start offset: `StepUpMax + 0.002f` (minimum `0.2f`)
- Ground tolerance: `±0.02f`
- CCD step length: `CapsuleRadius / 4f` (minimum `0.01f`)
- CCD max iterations: `4`
- Skin thickness: `radius * 0.2f` (minimum `0.01f`)

**Planet walking:** uses the same **surface mode** hysteresis as `Rigidbody` (`RefreshPlanetSurfaceMode`: enter when radial ≥ crust − 6 m, leave when radial < crust − 10 m or `CameraBelowCrust`). On the outer crust it stands on `PlanetTerrain.SampleStandWorldRadius` (height cubemap + dig deltas; prefers fresh visible leaf shell on peaks). Caves use `SpherecastGameplay` / `RaycastDensityGameplay` (32 steps / 4 refine), not the editor 96-step pick. With compiled **`PlanetPhysics`** recipes, effective gravity and jump height scale via `PlanetConfig.SampleSurfaceGravity` / `SampleJumpHeightScale`.

**Requires:** CapsuleCollider (auto-added via `[Require]`)

---

## PlayerMovement

First-person / third-person player controller integrating input, camera control, and physics.

| Property             | Type      | Default          | Description                        |
|----------------------|-----------|------------------|------------------------------------|
| `MoveSpeed`          | `float`   | `4`              | Walking speed (units/sec)          |
| `SprintMultiplier`   | `float`   | `1.75`           | Sprint speed multiplier            |
| `LookSensitivity`    | `float`   | `90`             | Mouse look speed (deg/unit/sec)    |
| `FirstPerson`        | `bool`    | `true`           | First-person mode (vs third-person) |
| `FirstPersonOffset`  | `Vector3` | `(0, 1.7, 0)`   | Camera offset in first-person      |
| `ThirdPersonOffset`  | `Vector3` | `(0, 1.7, -3.5)` | Camera offset in third-person     |
| `CameraFollowLerp`   | `float`   | `12`             | Third-person camera smoothing      |
| `RotateBodyWithLook` | `bool`    | `true`           | Body follows camera yaw            |
| `TurnBodyWhileMoving`| `bool`    | `false`          | Body turns only when moving        |
| `JumpBufferSeconds`  | `float`   | `0.12`           | Jump input buffer (grace period)   |
| `DebugBypassMotor`   | `bool`    | `false`          | Teleport without physics           |

**Controls (default bindings):**
| Action | Input |
|--------|-------|
| Move | WASD / Arrow keys (Horizontal + Vertical axes) |
| Look | Mouse movement (Mouse X + Mouse Y axes) |
| Jump | Space (Jump action, buffered for `JumpBufferSeconds`) |
| Sprint | Left Shift (Sprint action) |
| Fire | Left Mouse Button (Fire1 action) |

**Pitch clamp:** -89° to 89° (prevents gimbal lock at poles)

**Lifecycle:**
- `Awake()` — resolves the Camera component, initializes yaw/pitch from Transform
- `Update()` — collects input, updates mouse look, drives camera position
- `FixedUpdate()` — calls `CharacterController.Simulate()` with the fixed delta time

**Requires:** CharacterController, CapsuleCollider (auto-added via `[Require]`)

---

## Rigidbody

Physics body component with force/impulse integration, trigger events, collider response, underwater behavior, and planet-relative gravity support.

| Property          | Type    | Default | Description |
|-------------------|---------|---------|-------------|
| `Mass`            | `float` | `1`     | Body mass used for force integration |
| `Drag`            | `float` | `0.05`  | Linear damping |
| `AngularDrag`     | `float` | `0.1`   | Angular damping |
| `UseGravity`      | `bool`  | `true`  | Applies gravity each fixed tick |
| `IsKinematic`     | `bool`  | `false` | Skip simulation and move manually |
| `Bounciness`      | `float` | `0.3`   | Bounce response on impact |
| `Friction`        | `float` | `0.5`   | Tangential energy loss on impact |
| `FreezeRotation`  | `bool`  | `false` | Disable angular rotation integration |
| `FreezePositionX` | `bool`  | `false` | Lock X translation |
| `FreezePositionY` | `bool`  | `false` | Lock Y translation |
| `FreezePositionZ` | `bool`  | `false` | Lock Z translation |
| `CollisionDetection` | `CollisionDetectionMode` | `Discrete` | `Continuous` sweeps fast bodies so they don't tunnel through thin colliders |
| `GravityScale`    | `float` | `1`     | Multiplier on `Physics.Gravity` (or planet gravity) |
| `Interpolation`   | `RigidbodyInterpolation` | `None` | `Interpolate` blends the rendered pose between fixed steps |

**Runtime state:**
- `Velocity` (world m/s), `AngularVelocity` (world rad/s)
- `InverseMass` (0 when kinematic), `InertiaTensor` (local diagonal, from the collider shape), `IsSleeping`
- `IsGrounded`, `GroundNormal`
- `IsUnderwater`, `UnderwaterDepth`
- `LocalUp` — world up relative to nearest planet (falls back to global +Y)

**Planet integration:**
- Finds nearest active `PlanetTerrain` (`FindNearestPlanetCached` — rebind after ~48 m or planet-count change)
- Applies gravity along `-LocalUp`; with **`PlanetPhysics`** graph nodes, uses `SampleSurfaceGravity` / `SampleAirDragMultiplier` for magnitude and drag
- **Surface mode** on the outer crust (enter crust − 6 m, leave crust − 10 m or `CameraBelowCrust`); caves stay on density probes
- Grounds with `SpherecastGameplay` / `RaycastDensityGameplay` along `-LocalUp` and `ResolveDensityPenetration` (floors, walls, ceilings throughout the interior)
- Uses `UnderwaterQuery` for post FX (camera under the local water table). Planet swim movement is `RigidbodyPlayer.SwimOnPlanet()`; caves, dry slopes, and surface float stay dry

**Events:**
- `OnTriggerEnter(Collider)`, `OnTriggerStay(Collider)`, `OnTriggerExit(Collider)`
- `CollisionEntered`, `CollisionStayed`, `CollisionExited` (`Action<Collision>`)
- `OnCollisionEnter(Collider, Vector3 normal)` — **obsolete**; fires once per contact on enter (collider null for terrain)

**Behavior callbacks:** Same as `CharacterController` — `TriggerDispatcher` invokes **`Behavior.OnTrigger*`** on both bodies involved, in addition to these **events**. Collisions call **`Behavior.OnCollisionEnter/Stay/Exit(Collision)`** on both GameObjects with proper per-contact tracking. `Collision` has `collider` (null for terrain/planet/ground), `gameObject`, `rigidbody`, `point`, `normal`, `relativeVelocity`, `IsTerrain`. See [07 — 3D collision callbacks](07_Physics_And_Collision.md#3d-collision-callbacks-and-continuous-collision-detection).

**Methods:**
- `AddForce(force)`, `AddForce(force, ForceMode.Force | Acceleration | Impulse | VelocityChange)`, `AddImpulse(impulse)`
- `AddTorque(torque)`, `AddForceAtPosition(force, worldPoint)` and `AddImpulseAtPosition(impulse, worldPoint)` (also add the lever-arm torque), `GetPointVelocity(worldPoint)`
- `MovePosition(worldPos)`, `MoveRotation(worldRot)`
- `WakeUp()` — wakes sleeping rigidbodies

Dynamics, contacts, sleeping, interpolation and the `ProjectSettings/physics.json` options (gravity, fixed timestep, the Y = 0 fallback ground plane) are described in [07 — Rigid body dynamics](07_Physics_And_Collision.md#rigid-body-dynamics).

---

## PhysicsJoint

Connects this object's `Rigidbody` to `ConnectedBodyPath` (or `ConnectedBody` from code), or to a world point when empty. Types: **Fixed**, **Hinge** (limits, motor), **Spring**, **Slider**, **BallSocket**, **Distance** (rod, or rope with `DistanceIsMaxOnly`).

| Property | Default | Description |
|---|---|---|
| `Type` | `Fixed` | Joint type |
| `Anchor` / `ConnectedAnchor` | `(0,0,0)` | Local anchor on each body (world point without a connected body); rotates with the body |
| `AutoConfigureConnectedAnchor` | `false` | Snap the connected anchor to this body's anchor on the first step |
| `Axis` | `(0,1,0)` | Hinge / slider axis in this body's local space |
| `BreakForce` / `BreakTorque` | `0` | N / N·m that break the joint (0 = never) |
| `SpringForce` / `SpringDamper` / `SpringTargetDistance` | `100` / `10` / `0` | Spring stiffness (N/m), damping (N·s/m), rest length |
| `Distance` / `DistanceIsMaxOnly` | `-1` / `false` | Rod length (−1 = initial distance); rope mode |
| `UseLimits`, `LimitMin` / `LimitMax` | off, `-45` / `45` | Hinge angle limits (degrees from the start pose) |
| `UseMotor`, `MotorTargetVelocity`, `MotorForce` | off, `0`, `10` | Hinge motor speed (deg/s) and max torque (N·m) |

Runtime: `IsBroken`, `CurrentForce`, `CurrentTorque`, `HingeAngle`, event `OnJointBreak`, `Break()`, `Repair()`. Behaviors implementing `IJointBreakHandler` get `OnJointBreak(joint, force)`. See [07 — Physics Joints](07_Physics_And_Collision.md#physics-joints).

---

## TriggerVolume

Inspector-driven trigger presets and filters. Add to the **same GameObject** as a **trigger** collider (`IsTrigger` = true). Full behavior, gizmo colors, and reaction list semantics are documented in [07 — Physics and Collision](07_Physics_And_Collision.md#triggers-and-triggervolume).

| Area | Summary |
|------|--------|
| **Presets** | `Custom`, `DamageZone`, `Checkpoint`, `SceneLoad`, `Activation` |
| **Filters** | `LayerMask`, `TagFilter`, `OneShot`, `CooldownSeconds` |
| **Damage** | `DamagePerSecond` on **Stay** to `IDamageable` on the **other** object; sample **`Health`** in Standard Assets |
| **Reactions** | Serialized parallel lists for **On enter** / **On exit** (`LoadScene`, `SetObjectEnabled`, `PublishChannel` → `TriggerVolumeSignal` on `EventBus`) |

---

## PlanetTerrain

Planet terrain component for cube-sphere worlds with a **height-cubemap shell**, biome-baked splat materials, and **crust-band caves** under the heightfield.

| Property                | Type    | Default | Description |
|-------------------------|---------|---------|-------------|
| `Radius`                | `float` | `1000`  | Base planet radius. Worlds can use 10× (10000); layout noise is capped so continents stay planet-scale |
| `SeaLevelFraction`      | `float` | `0.55`  | Sea level fraction of terrain min/max range (overridden by graph ocean `FillFraction` when present) |
| `MaxLodDepth`           | `int`   | `6`     | Maximum quadtree LOD depth |
| `ChunkSize`             | `int`   | `32`    | Chunk mesh/voxel resolution |
| `LodDistanceMultiplier` | `float` | `5.0`   | LOD split tuning |
| `Seed`                  | `int`   | `42`    | Planet generation seed |
| `EnableCaves`           | `bool`  | `true`  | Enable interior cave carving (per-biome `CavesEnabled` still applies) |
| `EnableWater`           | `bool`  | `true`  | Enable planet water (orbit shell + per-chunk patches) |
| `UseVoxelWater` / `VoxelWaterResolution` / `VoxelWaterFloodCaves` | `bool` / `int` / `bool` | `false` / `16` / `true` | Build 3D volumetric Transvoxel water chunks (`PlanetVoxelWaterGenerator`, synced from Biome Graph `Output` node) and flood dug trenches/caves below sea level |
| `WaterWaveScale` / `WaterWaveSpeed` | `float` | `1` | Gerstner swell size and animation (0–3) |
| `WaterRippleStrength` / `WaterRippleScale` | `float` | `1` / `1` | Procedural surface ripple normal strength and scale |
| `WaterRoughness` | `float` | `0.08` | GGX sun-glint roughness |
| `WaterFresnelPower` / `WaterReflectivity` / `WaterTransparency` | `float` | `4.2` / `0.72` / `0.78` | Fresnel and reflection/transparency |
| `WaterScatterStrength` | `float` | `0.55` | Turquoise subsurface scatter |
| `WaterFoamEnabled` / `WaterFoamIntensity` / `WaterFoamThreshold` / `WaterFoamColor` | — | on / `0.55` / `0.45` / near-white | Crest and shore foam |
| `CustomizeUnderwater` | `bool` | `false` | When **true**, overrides biome tint, fog density, caustic strength, distortion |
| `UnderwaterTint`, `UnderwaterFogDensity`, `UnderwaterCausticStrength`, `UnderwaterDistortion` | — | see Inspector | Used when `CustomizeUnderwater` or as fallbacks from compile tables |
| `UnderwaterCausticScale` / `UnderwaterCausticSpeed` | `float` | `1` | Caustic UV scale and scroll |
| `UnderwaterAbsorption` / `UnderwaterGodRays` / `UnderwaterParticles` | `float` | `1` / `0.45` / `0.35` | Depth absorption, god rays, marine snow |
| `UnderwaterVignette` / `UnderwaterChromatic` | `float` | `0.38` / `0.25` | Edge vignette and chromatic aberration |
| `MaxActiveChunks`       | `int`   | `120`   | Hard cap of active runtime chunk meshes |
| `PlanetAssetPath`       | `string`| `""`    | `.planet` path for loading/saving planet config + style references |
| `BiomeGraphPath`        | `string`| `""`    | `.biomegraph` path to load/auto-apply |
| `VoxelIsoSearchRange`   | `float` | `96`    | Radial voxel density search range around the base surface |
| `VoxelIsoSearchSteps`   | `int`   | `20`    | Density samples along the radial ray per vertex |
| `MaxEditCommandsPerUpdate` | `int` | `8`    | Runtime voxel edit commands consumed each chunk update |
| `MaxEditDirtyLeavesPerUpdate` | `int` | `96` | Cap of quadtree leaves invalidated by edits per update |
| `DefaultManipulationStrength` | `float` | `10` | Default density delta when dig/build strength is omitted |
| `DefaultManipulationFalloff` | `float` | `0.6` | Default brush falloff used by dig/build APIs |

**Runtime config (via `PlanetConfig`, adjusted by `ApplyChunkBudgets`):**
- `VolumetricMaxCellSize` — cave-band leaf refinement threshold (**3.5** orbit; **11** when `CameraBelowCrust`)
- `EnableTransvoxelTransitions` — Lengyel transition cells on crust-cave LOD seams
- Outer crust is always a height-cubemap shell; fine leaves may add a Transvoxel crust-cave mesh
- Play dig routing: **down** → height deltas; **shallow wall** → terrace brush; **tall wall** → occupancy tunnels (+ shell mouth). Pass **`digDirection`** and **`surfaceNormal`** for correct sideways routing. While `SurfaceBakePending`, a scratch cubemap may hold deltas only until the graph bake completes (`HasBaseHeights`)
- Play interior (inside crust latch): `MaxLodDepth` up to **6**, leaf cap **~120–160**, **~14** generation schedules per update; orbit play uses **32–64** leaves, depth **4–5**, **6** schedules
- Play LOD is driven by **Game View only**; Scene View renders but does not split/merge during Play

**Key methods:**
- `SavePlanetAsset()` / `LoadPlanetAsset()` — persist/load `.planet` JSON and `.planetvox` sidecar
- `SyncLiveConfig(updateWater)` — push live LOD/chunk/water property edits directly onto `Config` (and toggle/rebuild `WaterGO`) without a full surface rebake
- `RebuildFromSettings()` — rebuild chunks and schedule an async surface cubemap bake from current live properties without reverting to a saved `.planet` file
- `SaveVoxelEdits()` / `LoadVoxelEdits(voxelEditsPath?)` — write/read sidecar v3 (sparse `HeightDeltaSparse` preferred; legacy v1/v2 strokes and full faces still load). If the cubemap is not ready at load time, height deltas are held until `ApplySurfaceBakeResult`
- `WorldToLocal` / `LocalToWorld` / `WorldToLocalLength` / `LocalToWorldLength` — `PlanetSpace` conversion
- `RaycastDensity` / `Spherecast` — volumetric field; fills `PlanetDensityHit`
- `RaycastDensityGameplay` / `SpherecastGameplay` — gameplay quality **32** steps / **4** refine
- `RaycastHeightfield` — edited height cubemap march
- `RaycastDigTarget` / `RaycastPaintSurface` — play/editor paint pick (pits, tunnel mouths, crust projection)
- `Raycast` — heightfield unless tunnelled mouth; then density
- `TrySampleWorldDensity(worldPos, out density)` — same field as meshing (negative solid, positive air)
- `LastDigTiming` — last play stroke breakdown (brush / terrace / tunnel / preview sub-timings)
- `Spherecast(...)` — thick density query
- `SampleCollisionRadius(sphereDir)` — alias for `SampleStandWorldRadius` (height cubemap + dig deltas)
- `SampleStandWorldRadius(sphereDir)` — fast player stand; prefers fresh visible leaf shell radius on peaks; no per-tick river carve
- `SampleUndugStandWorldRadius(sphereDir)` — base cubemap without dig deltas (dry land pits vs ocean basins)
- `SampleSurfaceRadius(sphereDir)` — edited height cubemap radius (water, orbit, vegetation). Not cave contact
- `DigSphere(worldCenter, radius, strength, falloff, digDirection, surfaceNormal)` — routed height / terrace / tunnel / build (see Planet System doc)
- `BuildSphere` — add occupancy or raise height per route
- `BuildSphere(worldCenter, radius, strength, falloff)` — add density
- `SmoothSphere(worldCenter, radius, strength, falloff)` — blend neighborhood density toward a local average
- `FlattenSphere(worldCenter, radius, strength, falloff, targetDensity)` — pull density toward a target iso
- `SetVoxelDensity(worldPos, targetDensity)` — small sphere that matches current density to a target
- `ClearVoxelEdits(rebuildNow)` — clears the live overlay; sidecar updates on the next save

**Runtime rendering note:**
- Planet chunk child GameObjects are not spawned; terrain is rendered from chunk-manager leaf mesh caches (`PlanetChunkMeshCache` keyed by `RecipeHash` + edit stamp).
- **Planet water (two-tier):** chunk `GeneratedWaterMesh` patches are **always preferred**. The uniform `WaterGO` orbit shell is a far-orbit silhouette only (no chunk patches, camera farther than ~1.6× radius, not inside crust). Inland lakes sit in the hole; oceans skip continent land; volcano calderas can be lava (slot 6).
- Water is drawn after planet atmosphere and clouds; depth write off, `DepthFunc.Lequal`.
- Graph compile bakes a `PlanetClimateAtlas` and binds flora/scatter/fauna companions when present; auto-adds **`PlanetAmbientAudio`** when `AmbientSoundscape` nodes compile, and attaches **`PlanetLifeStreaming`** landmark streaming when `LandmarkPOI` recipes exist. **`Clearing`** masks suppress trees in forest (optionally keeping grass) via `PlanetVegetationSystem` / `PlanetWholePlanetForest`.
- Interior cave lighting skips atmosphere below crust, applies cavity AO, and planet leaves participate in the shadow depth pass.

See the Planet System doc for full pipeline details.

---

## PlanetManipulator

Convenience runtime brush component for calling `PlanetTerrain` voxel manipulation APIs from scripts.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Mode` | `PlanetManipulationMode` | `Dig` | Brush mode (`Dig` or `Build`) |
| `Radius` | `float` | `12` | Brush radius in world units |
| `Strength` | `float` | `10` | Density delta magnitude per apply |
| `Falloff` | `float` | `0.6` | Edge softness (0 hard, 1 soft) |
| `MaxRatePerSecond` | `float` | `8` | Max automatic apply rate |
| `AutoApply` | `bool` | `false` | If enabled, rays from this GameObject toward (then away from) the planet center and paints the **surface hit**, not the pivot |

**Key methods:**
- `ApplyAt(worldPos)` — apply using current `Mode`
- `DigAt(worldPos, radius?, strength?)` — explicit dig call
- `BuildAt(worldPos, radius?, strength?)` — explicit build call

Use this when gameplay scripts want a reusable brush/tool behavior instead of manually locating `PlanetTerrain`.

---

## Skybox

Defines the sky background, ambient lighting, and sun direction for the scene.

| Property        | Type       | Default   | Description                              |
|-----------------|------------|-----------|------------------------------------------|
| `Top`           | `Color`    | `#1f1f1f` | Sky gradient top color                   |
| `Bottom`        | `Color`    | `#0a0a0a` | Sky gradient bottom color                |
| `Ambient`       | `float`    | `0.90`    | Global ambient light level (0-1)         |
| `Texture`       | `Texture2D`| `null`    | Equirectangular sky texture              |
| `TexturePath`   | `string`   | `null`    | Path to sky texture file                 |
| `TextureBlend`  | `float`    | `1.0`     | Blend between gradient and texture (0-1) |
| `Yaw`           | `float`    | `0`       | Sky rotation around Y axis (degrees)     |
| `SunElevation`  | `float`    | `45`      | Sun angle above horizon (degrees, 0=horizon, 90=overhead) |

**47 built-in skybox textures** are included in `Standard Assets/Skybox/` (sky_01_2k.png through sky_47_2k.png).

The Sky shader renders:
- A gradient blend between `Top` and `Bottom` colors
- An equirectangular texture mapped to the sky sphere (blended by `TextureBlend`)
- A sun glow effect at the position defined by `SunElevation` and `Yaw`

The `SunElevation` and `Yaw` properties also control the direction of the main directional light for shadow mapping.

---

## Terrain

Heightmap-based terrain with multi-material splatmap painting, chunking for performance, LOD, tree painting, and O(1) heightmap collision. See the Terrain System document for full tool and painting details.

| Property            | Type           | Default   | Description                              |
|---------------------|----------------|-----------|------------------------------------------|
| `ResX`              | `int`          | `129`     | Height samples along X (min: 2)          |
| `ResZ`              | `int`          | `129`     | Height samples along Z (min: 2)          |
| `SizeX`             | `float`        | `100`     | World width in X                         |
| `SizeZ`             | `float`        | `100`     | World depth in Z                         |
| `HeightScale`       | `float`        | `20`      | Height multiplier in Y                   |
| `Heights`           | `float[]`      | `new float[129*129]` | Heightmap data (0 to 1 range, row-major) |
| `Holes`             | `bool[]`       | `null`    | Per-vertex hole mask (null = no holes)   |
| `UseChunking`       | `bool`         | `true`    | Enable chunk-based rendering             |
| `ChunkSize`         | `int`          | `65`      | Vertices per chunk edge (typically pow2+1) |
| `LodLevels`         | `int`          | `3`       | LOD levels per chunk (1-3)               |
| `LodDistanceNearChunks` | `float`   | `4`       | LOD 0/1 band = chunk size × this         |
| `LodDistanceMidChunks`  | `float`   | `10`      | LOD 1/2 band = chunk size × this (if LOD ≥ 3) |
| `LodHysteresisWorld`    | `float`   | `0`       | Hysteresis margin (world units) on LOD switches |
| `CollisionLodStep`      | `int`     | `1`       | Vertex step for physics `MeshCollider` (1 = full) |
| `Layers`            | `List<TerrainLayer>` | `[]` | Terrain texture layers (up to 8)         |
| `Splatmap0`         | `float[]`      | `null`    | Per-vertex layer weights for layers 0-3 (RGBA, length = ResX*ResZ*4) |
| `Splatmap1`         | `float[]`      | `null`    | Per-vertex layer weights for layers 4-7  |
| `TerrainAssetPath`  | `string`       | `""`      | Path to `.terrain.json` or `.terrain.bin` |
| `AutoLoadOnStart`   | `bool`         | `true`    | Load terrain data on startup             |
| `AutoSaveOnChange`  | `bool`         | varies    | Auto-save after every modification       |

**Runtime flags (not serialized):** `NeedsAssetSave` — set when height/splat data changes; cleared on successful save/load (used by `TerrainStreamer` when unloading tiles).

**Key methods:**
- `SetHeight(x, z, h)` / `GetHeight(x, z)` — individual height sample access
- `SampleHeightWorld(worldX, worldZ, out worldY, out normal)` — O(1) bilinear interpolation height query
- `RebuildMesh()` — full terrain mesh rebuild
- `RebuildArea(minVx, minVz, maxVx, maxVz)` — partial rebuild for brush strokes
- `RebuildDirtyChunks(rebuildCollision)` — rebuild only modified chunks
- `UpdateLOD(cameraPos)` — select LOD level per chunk based on camera distance
- `FinalizeStroke()` — rebuild collision mesh at full resolution after a brush stroke
- `Save()` / `Load()` — persist to/from terrain asset file (JSON or binary per path)
- `EnsureSplatmaps()` — allocate splatmap arrays if needed
- `MarkSplatmapDirty()` / `ClearSplatmapDirty()` — GPU re-upload tracking
- `MarkChunksDirty(minVx, minVz, maxVx, maxVz)` / `MarkAllChunksDirty()` — chunk dirty tracking

**LOD thresholds:** Configurable via **`LodDistanceNearChunks`** and **`LodDistanceMidChunks`** (multipliers on chunk world size). Optional **`LodHysteresisWorld`** reduces LOD popping.

**Requires:** MeshFilter, MeshRenderer, MeshCollider (auto-added via `[Require]`)

---

## TerrainStreamer

Loads and unloads **`Terrain`** tile children around a moving world focus (camera). See **Terrain System** for behavior details.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `StreamingEnabled` | `bool` | `true` | When `false`, sync does not spawn/despawn tiles |
| `TilesSubfolder` | `string` | `Assets/Terrain/StreamedWorld` | Project-relative folder for `tile_X_Y` assets |
| `TileWorldSize` | `float` | `100` | World size of each square tile |
| `RingRadius` | `int` | `2` | Chebyshev radius of tiles to keep loaded |
| `TileResolutionX` / `TileResolutionZ` | `int` | `129` | Heightmap resolution per new tile |
| `TileHeightScale` | `float` | `20` | Height scale for new tiles |
| `TileChunkSize` | `int` | `65` | Chunk size for new tiles |
| `TileUseChunking` | `bool` | `true` | Chunking for new tiles |
| `TileLodLevels` | `int` | `3` | LOD levels for new tiles |
| `SaveTilesAsBinary` | `bool` | `false` | New tiles use `.terrain.bin` instead of `.terrain.json` |
| `CollisionRingRadius` | `int` | `1` | Tiles within this Chebyshev distance of the center tile keep **`MeshCollider`** enabled; `-1` = all tiles |

**Static API:** `TerrainStreamer.SyncAll(Vector3 worldFocus)` — call is already wired from Scene/Game/Player views.

---

## Tree

Procedural or imported tree/vegetation component with wind animation support and LOD.

### Procedural Parameters
| Property             | Type           | Default   | Description                        |
|----------------------|----------------|-----------|------------------------------------|
| `TrunkHeight`        | `float`        | `3`       | Trunk height                       |
| `TrunkRadiusBottom`  | `float`        | `0.25`    | Bottom trunk radius                |
| `TrunkRadiusTop`     | `float`        | `0.12`    | Top trunk radius                   |
| `TrunkSegments`      | `int`          | `8`       | Trunk circumference detail         |
| `Shape`              | `CanopyShape`  | `Sphere`  | Canopy shape: `Sphere`, `Cone`, `LayeredCone` |
| `CanopyRadius`       | `float`        | `2`       | Canopy width                       |
| `CanopyHeight`       | `float`        | `2.5`     | Canopy height                      |
| `CanopySegments`     | `int`          | `10`      | Canopy detail level                |
| `CanopyLayers`       | `int`          | `3`       | Layers for LayeredCone shape       |

### Import Mode Parameters
| Property              | Type     | Default | Description                        |
|-----------------------|----------|---------|------------------------------------|
| `ModelPath`           | `string` | `""`    | Path to imported 3D model (overrides procedural) |
| `Lod1Path`            | `string` | `""`    | Path to LOD 1 model               |
| `Lod2Path`            | `string` | `""`    | Path to LOD 2 model               |
| `TrunkMaterialPath`   | `string` | `""`    | Material for trunk                 |
| `CanopyMaterialPath`  | `string` | `""`    | Material for canopy                |

### Wind Parameters
| Property        | Type    | Default | Description                        |
|-----------------|---------|---------|------------------------------------|
| `WindSway`      | `float` | `0.6`   | Wind animation intensity (0-1)     |
| `WindSpeed`     | `float` | `1`     | Wind animation speed multiplier    |
| `IsVegetation`  | `bool`  | `true`  | Enable wind vertex animation       |

**Modes:**
- **Procedural** — generates trunk + canopy meshes from parameters. Three canopy shapes: Sphere (UV sphere), Cone (single cone), LayeredCone (stacked overlapping cones)
- **Imported** — when `ModelPath` is set, loads a 3D model file instead of generating procedurally

**Methods:**
- `MarkDirty()` — mark for rebuild
- `RebuildTree()` — rebuild the tree mesh
- `GenerateProceduralTree(detail)` — generate procedural mesh (0-1 detail multiplier for LOD)

**Wind animation:** Trees marked `IsVegetation = true` receive vertex-based wind displacement in the standard shader, using time-based sine waves modulated by vertex height.

**Requires:** MeshFilter, MeshRenderer, TreeLOD (auto-added via `[Require]`)

---

## TreeTrunk

Marker on streamed/imported planet trees that carry a **trunk** `MeshCollider`.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Health` | `float` | `36` | Chopping / harvest durability |

**Planet physics:** `PhysicsCache` and `CollisionWorld` normally skip `MeshCollider` components parented under `PlanetTerrain` (heightfield owns the ground). `TreeTrunk` opts the host out of that skip so trunk meshes block `RigidbodyPlayer` planet walks. Streamed landmark buildings use **`LandmarkSolid`** on the root instead (see above).

**Spawn path:** `PlanetVegetationSystem.StampTrunkCollider` picks the best trunk `MeshFilter` (node/material name heuristics), assigns a `MeshCollider` mesh that is an **inflated copy** of that trunk geometry (~0.34 m world padding in XZ for capsule clearance), and adds `TreeTrunk` on the tree root.

---

## LandmarkSolid

Marker on the root of a biome-streamed landmark building (added by `PlanetLifeStreaming.EnsureLandmarkColliders` when a **LandmarkPOI** spawns).

| Property | Type | Description |
|----------|------|-------------|
| *(none)* | — | Presence only; walk ancestors with `LandmarkSolid.IsOn(GameObject)` |

**Planet physics:** opts the landmark subtree out of the “skip mesh colliders under `PlanetTerrain`” rule in `PhysicsCache` and `CollisionWorld`, same role as `TreeTrunk` for trees.

**Gameplay:** `RigidbodyPlayer` uses landmark hits for grounding, stepping (`TryStepOntoLandmark`), and sweep clearance. `PlanetFaunaTableBehavior` capsule-casts against landmark colliders only when blocking animal movement.

---

## TreeLOD

Automatic level-of-detail for tree/vegetation objects based on camera distance, with billboard impostor support.

| Property          | Type         | Default | Description                        |
|-------------------|--------------|---------|------------------------------------|
| `Lod0`            | `Mesh`       | `null`  | Full detail mesh                   |
| `Lod1`            | `Mesh`       | `null`  | Medium detail mesh                 |
| `Lod2`            | `Mesh`       | `null`  | Low detail mesh                    |
| `Lod1Start`       | `float`      | `15`    | Distance (meters) to switch to LOD 1 |
| `Lod2Start`       | `float`      | `30`    | Distance to switch to LOD 2       |
| `ImpostorStart`   | `float`      | `55`    | Distance to switch to billboard    |
| `BillboardAtlas`  | `Texture2D`  | `null`  | Billboard texture atlas            |
| `AtlasCols`       | `int`        | `8`     | Number of yaw slices in atlas      |
| `AtlasRows`       | `int`        | `1`     | Number of rows in atlas            |
| `BillboardHeight` | `float`      | `6`     | Billboard quad height              |
| `BillboardWidthMul`| `float`     | `0.6`   | Billboard width multiplier         |
| `UprightYAxis`    | `bool`       | `true`  | Keep billboard upright on Y axis   |

**Runtime properties:**
- `CurrentLod` — 0=full, 1=medium, 2=low, 3=billboard
- `IsBillboard` — true when `CurrentLod == 3`
- `LastYawSlice` — current atlas slice from camera angle

**Methods:**
- `PickMeshOrNullForBillboard(dist, fallback)` — returns the appropriate LOD mesh or null (for billboard)
- `ComputeYawSlice(camPos, objPos)` — computes the atlas column from camera-to-object yaw angle
- `UpdateLOD(cameraPos)` — updates LOD level based on camera distance

---

## Water

Water surface rendering with Gerstner wave displacement, Fresnel-based transparency, foam, and underwater effects.

**Key features:**
- **Two-layer Gerstner waves** — realistic ocean wave displacement computed in the vertex shader
- **Fresnel-based transparency** — more transparent when looking straight down, more reflective at glancing angles
- **Foam rendering** — white foam on wave crests and shore boundaries
- **Sky reflection** — reflects the skybox for realistic water surface appearance
- **Specular highlights** — sun specular on the water surface
- **Underwater post-processing** — when the camera is below the surface, `PostProcess.frag` applies Voronoi caustics, god rays, marine snow, Beer-Lambert absorption, refraction wobble, chromatic edges, and vignette (see `UnderwaterQuery`)

| Property group | Fields |
|----------------|--------|
| Geometry | `Width`, `Length`, `Resolution` |
| Waves | `WaveAmplitude/Frequency/Speed/Direction/Steepness`, second layer `Wave2*` |
| Appearance | `ShallowColor`, `DeepColor`, `FresnelPower`, `Reflectivity`, `Transparency`, `FoamEnabled`, `FoamDepthThreshold`, `FoamIntensity`, `FoamColor` |
| Underwater | `UnderwaterTint`, `UnderwaterFogDensity`, `UnderwaterCausticStrength`, `UnderwaterCausticScale`, `UnderwaterCausticSpeed`, `UnderwaterDistortion`, `UnderwaterAbsorption`, `UnderwaterGodRays`, `UnderwaterParticles`, `UnderwaterVignette`, `UnderwaterChromatic`, `UnderwaterBuoyancy`, `UnderwaterDrag`, swim speeds on `Rigidbody` / player |

Planet chunk water uses the same underwater uniforms when diving on a `PlanetTerrain` world; tune the matching fields on **`PlanetTerrain`** (see above).

The Water shader computes wave normals per-vertex and passes them to the fragment shader for realistic specular and Fresnel calculations.

---

## ParticleEmitter

Billboard particle system with emission shapes, sub-emitters, and preset configurations.

**Key features:**
- **Billboard particles** — always face the camera with per-particle rotation
- **GPU-instanced rendering** — dynamic per-GL-context instance VBO (`GPUParticleBatcher` owned by `ResourceCache`) using `glVertexAttribDivisor` + `glDrawArraysInstanced`, uploading an interleaved 48-byte/instance buffer (`aInstPosSize`, `aInstColor`, `aInstParams`) from a pooled CPU staging array with zero per-frame allocations and a single draw call per emitter (no 128-particle uniform batch cap)
- **Optional sprite-sheet flipbook animation** — `FlipbookColumns` and `FlipbookRows` (default `1, 1`) animate UV frames over particle lifetime when an albedo texture is assigned on the emitter's `MeshRenderer` material
- **Emission shapes** — `Sphere`, `Cone`, `Box` with configurable dimensions. **Cone** emissions align to `EmissionDirection` (not fixed world +Y)
- **Particle look** — `Look` enum: `Billboard` (soft circle), `Streak` (rain/snow), `Flame` (teardrop rising from the particle base). Fire preset uses `Flame`
- **Sub-emitters** — spawn additional particles on collision, death, or other events
- **Soft circular particles** — alpha falloff from center to edge for smooth appearance
- **Planet-aware precipitation support**:
  - optional planet gravity alignment (`UsePlanetGravity`, `AlignEmissionToGravity`)
  - configurable emission direction (`EmissionDirection`)
  - optional surface termination (`StopOnPlanetSurfaceHit`)
  - nearest-planet lookup for surface checks is resolved once per emitter update and reused across particles
  - **`SetCameraFrustumSpawn(...)`** — spawn across the active camera frustum (origin/forward/right/up, FOV, aspect, near/far, lift along planet-up). Used by `PlanetWeatherController` for biome rain/snow layers
  - **`SetViewProjectionSpawn(...)`** — alternate spawn path from view/projection matrices (coverage from projection `M11`/`M22`)
  - rain streak mode: `StretchAlongVelocity` + `StretchLength` elongate billboards along fall direction
  - when the nearest planet has compiled **`PlanetPhysics`** recipes, gravity and air-drag multipliers follow `PlanetConfig.SampleSurfaceGravity` / `SampleAirDragMultiplier` (same as `Rigidbody`)

### Rendering, Curves, Bursts and Collision
| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `BlendMode` | `ParticleBlendMode` | `Auto` | `Alpha`, `Additive`, `Premultiplied`; `Auto` keeps the legacy choice per look/preset (`EffectiveBlendMode`) |
| `TexturePath` | `string` | `""` | Particle texture (falls back to the `MeshRenderer` albedo) |
| `SortByDistance` | `bool` | `true` | Back-to-front sort for alpha/premultiplied blending (additive never sorts) |
| `Lit` | `bool` | `false` | Ambient + sun + nearest point lights tint the particle |
| `IsWeather` | `bool` | `false` | Drawn in the full-screen weather overlay pass (legacy `BiomeWeatherPrecipitation_*` names still count) |
| `SizeOverLifetime` / `ColorOverLifetime` / `AlphaOverLifetime` | `Vector4` | `(0,⅓,⅔,1)` | 4-key curves evaluated over normalized age; the default reproduces the old linear start→end lerp |
| `SpeedOverLifetime` | `Vector4` | `(1,1,1,1)` | Velocity multiplier curve |
| `BurstCount` / `BurstInterval` / `BurstCycles` / `BurstDelay` | `int`/`float`/`int`/`float` | `0` / `1` / `1` / `0` | Burst schedule after `Play()` (`BurstCycles = 0` repeats forever) |
| `Collision` | `ParticleCollisionMode` | `None` | `Plane` (`CollisionPlaneNormal`, `CollisionPlaneOffset`) or `World` (physics raycast) |
| `Bounce` / `CollisionFriction` / `KillOnCollision` | `float`/`float`/`bool` | `0.3` / `0.9` / `false` | Collision response |

**Script API:** `Emit(count, worldPosition?)` spawns particles immediately (does not start continuous emission); `EvaluateOverLifetime(t, out size, out color)`.

### Presets
| Preset   | Description                                |
|----------|--------------------------------------------|
| `Fire`   | Flame-shaped upward particles (`ParticleLook.Flame`) |
| `Smoke`  | Gray billowing particles with slow rise     |
| `Sparks` | Bright fast-moving particles with gravity   |
| `Rain`   | Downward-falling elongated particles        |
| `Snow`   | Slow-falling white particles with drift     |
| `Dust`   | Small slowly-dispersing particles           |

---

## PostProcessVolume

Post-processing effects applied as a full-screen pass after scene rendering. Supports priority-based volume blending with global and local scope.

**Available effects:**
| Effect | Description |
|--------|-------------|
| **Bloom** | Multi-level mip-chain bloom (`BloomThreshold`, `BloomKnee` soft knee, `BloomIntensity`, `BloomIterations` = mip levels, max 8) |
| **Auto Exposure** | Eye adaptation from average scene luminance (`AutoExposureEnabled`, `AutoExposureKey`, `AutoExposureMin/Max`, `AutoExposureSpeedUp/Down`); HDR scenes only |
| **SSAO** | Screen-space ambient occlusion (radius, intensity, bias, sample count, depth sigma) |
| **SSR** | Screen-space reflections (ray steps, roughness cutoff, max distance) |
| **TAA** | Temporal anti-aliasing (frame blend, sharpen) |
| **Fog** | World-position Distance & Height Fog reconstructed from `uDepthTex` |
| **Volumetric Fog** | Ray-marched volumetric scattering with shadow sampling, height falloff, and 3D noise |
| **Color Grading** | Brightness, Contrast, Saturation, Exposure, `ColorFilter` (RGB multiplier), `Lift` / `Gamma` / `Gain` (shadows / midtones / highlights; neutral = 0 / 1 / 1) |
| **Tone Mapping** | HDR to LDR conversion (Reinhard or ACES methods) |
| **Vignette** | Darkened edges around the screen |
| **Motion Blur** | Camera movement only (`MotionBlurEnabled`, `MotionBlurIntensity` 0.5 = share of the frame the shutter is open). Off by default |
| **Sun Shafts** | Light streaks from the main directional light (`SunShaftsEnabled`, `SunShaftsIntensity` 0.35). Off by default |
| **Sharpen** | `SharpenEnabled`, `SharpenAmount` 0.35. Off by default |
| **Chromatic Aberration** | `ChromaticAberrationEnabled`, `ChromaticAberrationIntensity` 0.25. Off by default |
| **Film Grain** | `FilmGrainEnabled`, `FilmGrainIntensity` 0.2. Off by default |
| **FXAA** | Fast approximate anti-aliasing |
| **Depth of Field** | 2-pass separable bokeh DoF (`DepthOfField.frag.glsl`) with focus distance, aperture, focal length, and near/far blur scales |
| **Underwater** | Voronoi caustics, god rays, marine snow, Beer-Lambert absorption, dual-frequency refraction wobble, chromatic aberration, vignette, and tint/fog when the camera is below water (tune on `Water` or `PlanetTerrain`) |

**Typical usage:** add to a camera GameObject, or let `PlanetPlayerSpawner` attach one at play spawn when `AttachPostProcess` is enabled.

### Volumetric Fog Properties

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `VolumetricFogEnabled` | `bool` | `false` | Enable volumetric fog rendering |
| `VolumetricFogDensity` | `float` | `0.02` | Base fog density for scattering |
| `VolumetricFogAnisotropy` | `float` | `0.3` | Henyey-Greenstein scattering anisotropy (-1 to 1; positive = forward scattering) |
| `VolumetricFogScattering` | `float` | `1.0` | In-scattered light intensity multiplier |
| `VolumetricFogHeightFalloff` | `float` | `0.1` | Height-based density falloff rate |
| `VolumetricFogBaseHeight` | `float` | `0` | Base height of the fog volume (world Y) |
| `VolumetricFogNoiseScale` | `float` | `0.1` | Scale of 3D noise applied to fog density |
| `VolumetricFogNoiseSpeed` | `float` | `0.5` | Animation speed of the noise pattern |
| `VolumetricFogMaxDistance` | `float` | `200` | Maximum ray march distance |
| `VolumetricFogColor` | `Vector3` | `(1,1,1)` | Color tint for the volumetric fog (RGB) |
| `VolumetricFogSteps` | `int` | `32` | Number of ray march steps (higher = better quality, lower performance) |

**Features:**
- **Priority system** — higher-priority volumes override lower ones
- **Global/Local scope** — global volumes affect the entire scene; oriented-box local volumes blend smoothly around the camera via `PostProcessVolume.SampleBlended(...)`
- **Editor & Player parity** — Editor `GameView` and desktop `Engine.Player` run the full deferred stack (SSAO + SSR + Volumetric Fog + TAA + DoF + PostProcess) when deferred is enabled. **Xbox UWP** uses the same deferred stack when GBuffer and DeferredLight link (forward is the fallback). SSAO/SSR/TAA run on Xbox when deferred and the volume enable them.
- **Underwater integration** — automatically activates underwater effects when the camera is below a Water surface

---

## AudioSource

3D spatial audio emitter with distance rolloff, stereo panning with spread, Doppler, pause handling, streaming, and channel routing.

| Property        | Type           | Default  | Description                        |
|-----------------|----------------|----------|------------------------------------|
| `ClipPath`      | `string`       | `""`     | Audio file (`.wav`, `.ogg`, `.mp3`; `.flac`/`.aiff` on Windows) |
| `LoadMode`      | `AudioClipLoadMode` | `Auto` | `Auto` streams large files, `DecompressOnLoad` decodes the whole clip into memory, `Streaming` always streams |
| `Volume`        | `float`        | `1.0`    | Playback volume (0-2)              |
| `Pitch`         | `float`        | `1.0`    | Playback pitch multiplier          |
| `Loop`          | `bool`         | `false`  | Loop the audio clip                |
| `PlayOnAwake`   | `bool`         | `true`   | Start playback when entering play mode |
| `Mute`          | `bool`         | `false`  | Mute the audio source              |
| `IgnorePause`   | `bool`         | `false`  | Keep playing while the game is paused (UI clicks, pause-menu music) |
| `SpatialBlend`  | `float`        | `1.0`    | 0 = 2D (no spatialization), 1 = full 3D |
| `RolloffMode`   | `AudioRolloffMode` | `Linear` | `Linear`, `Logarithmic` or `Custom` (see below) |
| `MinDistance`    | `float`        | `1`      | Full volume up to this distance (`Linear` / `Logarithmic`) |
| `MaxDistance`    | `float`        | `50`     | `Linear`: silent here. `Logarithmic`: attenuation stops here. `Custom`: curve x = distance / MaxDistance |
| `CustomRolloffCurve` | `string`  | `"0:1, 0.1:0.6, 0.35:0.2, 1:0"` | `Custom` keys as `distance:volume` pairs, distance as a fraction of `MaxDistance` (0–1), linearly interpolated |
| `Spread`        | `float`        | `0`      | Stereo spread in degrees (0–360): 0 = point source (full pan), 90 = half pan, 180 = centered, 360 = mirrored |
| `DopplerLevel`  | `float`        | `0`      | Doppler pitch shift (0 = off, 1 = physical, up to 5); limited to one octave up or down |
| `Channel`       | `AudioChannel` | `SFX`    | Audio channel: Master, Music, or SFX |
| `MixerGroup`    | `string`       | `""`     | Optional `AudioMixer` group name (e.g. `SFX`, `Music`, `Footsteps`, `Weapons`, `Ambient`, `UI`, `Voice`); defaults to `Channel` when empty |

Read-only runtime state: `IsPlaying` (also true while the clip is still loading), `IsPaused`, `IsLoading`, `Velocity`, `CurrentDopplerPitch`.

**Volume computation:** Final volume = source volume × channel volume × master volume × mixer group effective volume × distance rolloff × occlusion. The mixer group is looked up once and cached until `MixerGroup`, `Channel` or the mixer hierarchy changes.

**Rolloff modes:**
- `Linear` (default, same as earlier versions) — 1 up to `MinDistance`, straight line to 0 at `MaxDistance`.
- `Logarithmic` — `MinDistance / distance` (inverse distance, like real sound). It stays at its `MaxDistance` value beyond `MaxDistance`, so raise `MinDistance` for loud sources.
- `Custom` — the `CustomRolloffCurve` keys. Example: `"0:1, 0.5:0.8, 1:0"` keeps the sound loud for the first half of the range.

**Pan computation:** Dot product of the listener's world right vector and the direction to the source, scaled by `SpatialBlend` and by `1 - Spread / 180`.

**Doppler:** Source and listener velocities are estimated from their world positions each frame (smoothed; jumps faster than 500 units/s count as teleports). Pitch multiplier = `(c + listenerApproachSpeed) / (c - sourceApproachSpeed)` with `c = 343` units/s, both speeds scaled by `DopplerLevel × SpatialBlend`, clamped to 0.5–2.

**Pause:** Gameplay sources pause while `Time.paused` is true, `Time.timeScale` is 0, or the editor's **Pause** button is pressed, and resume where they left off. Sources with `IgnorePause` keep playing. `Play()` during a pause starts the clip paused. `Pause()` / `UnPause()` are independent of the game pause (`UnPause()` does not override a game pause). `AudioManager.PauseAll()` pauses every source, including `IgnorePause` ones.

**Loading & streaming:** `Play()` never blocks. A clip that is not decoded yet decodes on a background thread and starts as soon as it is ready (`IsLoading` is true meanwhile). `Awake` preloads the clip, so `PlayOnAwake` sources usually start without delay. With `LoadMode = Auto`, compressed files over 1 MB (`AudioLoadPolicy.AutoStreamCompressedBytes`, about a minute at 128 kbps) and uncompressed files over 10 MB (`AutoStreamPcmBytes`) stream from disk through a ~2 s buffer instead of being decoded whole (a 4-minute song uses about 0.7 MB instead of about 85 MB).

**Formats:** `.ogg` (Vorbis) is decoded by **NVorbis** and, off Windows, `.mp3` by **NLayer**. Both are fully managed, so they work in every player (Windows, Linux, macOS, Android, Xbox). On Windows `.mp3`, `.wav`, `.aiff` and `.flac` use NAudio / Windows codecs (MP3 falls back to NLayer if the codec fails). Off Windows, `.flac` and `.aiff` are not supported: convert them to `.ogg` or `.wav`.

**Runtime & Backend:**
- Uses `AudioHandle` for playback control (volume, pitch, pan, loop, pause, resume, stop; `IsPaused`, `IsLoading`, `IsStreaming`).
- `AudioBackend.Play(path, volume, pitch, loop, mixerGroup, loadMode)` and `AudioBackend.Preload(path, loadMode)` are available to scripts as well.
- **Decoded PCM Clip Cache (`AudioClipCache`):** Decodes `.wav`, `.mp3`, `.ogg`, etc. once on the thread pool (`GetOrLoadAsync`; concurrent requests share one decode) into a thread-safe `44.1 kHz` stereo IEEE-float PCM buffer keyed by normalized file path + last-write timestamp (with LRU memory cap and automatic `ClearCache()` on project close / shutdown).
- **Shared Mixer Output (`AudioBackend`):** On Windows (NAudio), all active voices (`CachedSoundSampleProvider` for decoded clips, `StreamingSoundSampleProvider` for streamed ones; both with volume, stereo pan, linear-resampled pitch, loop, and pause) mix through a single shared `WaveOutEvent` + hierarchical `MixingSampleProvider` bus graph routed by `MixerGroup` up to `Master`, followed by `ReverbZone` processing.
- **OpenAL (Linux / macOS / Android players):** Clips decode to 16-bit PCM in the background and are cached (128 MB budget); streamed clips use a queue of four ~0.25 s buffers. Only mono clips are panned (OpenAL does not position stereo buffers).
- **Real-Time `AudioMixer` DSP Effects (`AudioMixerGroupProvider`):** Zero-allocation-per-callback stereo DSP chain wired for all 7 `AudioEffectType`s per mixer group (with parent-bus inheritance up to `Master`):
  1. `LowPassFilter` — biquad low-pass filter (`CutoffHz`, `Resonance`)
  2. `HighPassFilter` — biquad high-pass filter (`CutoffHz`, `Resonance`)
  3. `Echo` — circular stereo delay buffer with feedback (`Delay`, `Feedback`)
  4. `Reverb` — Schroeder/Freeverb 4-comb + 2-allpass damped feedback network (`DecayTime`, `Density`, `Diffusion`, `RoomSize`, `Damping`)
  5. `Chorus` — quadrature LFO-modulated short delay line (`Rate`/`RateHz`, `Depth`/`DepthMs`, `DelayMs`)
  6. `Distortion` — soft-clipping `tanh` waveshaper (`Drive`, `OutputGain`)
  7. `Compressor` — stereo-linked attack/release envelope follower (`Threshold`, `Ratio`, `AttackMs`, `ReleaseMs`, `MakeupGain`)
- **NAudio 3.0.1 (contributors):** Custom `ISampleProvider` implementations in `AudioClipCache`, `AudioBackend`, and `AudioMixerGroupProvider` implement `Read(Span<float>)` (required by NAudio 3.x) instead of the legacy `Read(float[], int, int)` overload.

---

## AudioListener

Audio listener component that provides the reference point for spatial audio calculations. Only one `AudioListener` should be active in the scene at a time.

**Provides:**
- World position for distance attenuation calculations (parented listeners use their true world position)
- World orientation (forward + right vectors, including parent rotation) for stereo panning
- `Velocity` (estimated each frame) for Doppler

---

## Animator

Skeletal animation state machine with bone-based animation support and GPU skinning integration.

**Features:**
- **Animation states** — each state references a property clip (`.anim`) and/or a bone clip (`.boneanim`)
- **State transitions** — switch between animation states (parameter, exit time, or duration-based)
- **Bone matrix computation** — computes per-bone transformation matrices each frame; reuses pose buffers (`SampleAllBonesInto`) instead of allocating each frame
- **`PoseVersion`** — bumped when the pose changes; `SkinnedMeshRenderer` skips bone-matrix rebuild when unchanged (LateUpdate, draw, and shadow pass share one solve)
- **GPU skinning integration** — passes bone matrices to `SkinnedMeshRenderer` for vertex deformation
- **Flexible bone matching** — handles bone name prefixes (e.g., "mixamorig:") for cross-format compatibility
- **Scene persistence** — `StateList`, `TransitionList`, and `DefaultStateName` are saved in `.scene` files and restored when Play mode stops
- **Recovery** — if an older scene has an `Animator` but no saved states, states are rebuilt from `{ModelPath}_Animations/*.boneanim` on the next `EnsureBuilt()`

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `PlayOnAwake` | `bool` | `true` | Start the default state when Play mode begins |
| `Speed` | `float` | `1.0` | Global playback speed multiplier |
| `DefaultStateName` | `string` | `""` | Name of the state to play on awake (often `Idle`) |
| `StateList` | `List<AnimStateDTO>` | empty | Persisted states (name, clip paths, editor layout) |
| `TransitionList` | `List<AnimTransitionDTO>` | empty | Persisted transitions between states (v2: layer + condition list) |
| `ApplyRootMotion` | `bool` | `false` | Move the GameObject by the root bone's motion each frame; the root bone's X/Z offset is removed from the pose. Loop-safe. |
| `RootBoneName` | `string` | `""` | Root-motion bone (empty = skeleton root) |
| `RootMotionScale` / `RootMotionIncludeY` | `float` / `bool` | `1` / `false` | Scale the delta; also apply vertical motion |
| `LayersJson` / `ParametersJson` | `string` | `""` | Persisted layers and parameter defaults (edit through the inspector) |

`PlayOnAwake = false` holds playback until `Play` or `CrossFade` is called.

**Parameters:** Float, Int, Bool, Trigger (with defaults). Script: `SetFloat/SetInt/SetBool/SetTrigger/ResetTrigger`, `AddParameter`, `GetParameter`.

**States:** a clip (bone and/or property) or a **Blend Tree** (`AddBlendTreeState`):
- *1D*: children at thresholds of one float parameter (linear between neighbours, clamped outside).
- *2D Simple Directional / Freeform Directional / Freeform Cartesian*: children at 2D positions driven by two float parameters. Weights always sum to 1. All motions share one normalized time so cycles stay in step.

**Transitions:** From (or *Any State*) → To, blend duration, optional exit time, and a list of conditions that must **all** pass: Float `Greater/Less`, Int `Equals/NotEquals/Greater/Less`, Bool `true/false`, `Trigger` (consumed when the transition fires). When both exit time and conditions are set, both are required. A transition with no conditions and no exit time never fires. Old single-condition scenes are migrated automatically (the first condition is still written to the old fields).

**Layers:** each layer has its own state machine, a weight (0–1), a blend mode (*Override*, or *Additive*: adds the motion relative to its first frame) and an optional bone mask (comma-separated bone names, optionally including children). API: `AddLayer`, `RemoveLayer`, `SetLayerWeight`, `SetLayerMask`, `Play(state, fade, layer)`, `CrossFade(state, fade, layer)`, `GetCurrentStateName(layer)`.

**Root motion:** translation only (rotation is not applied). `LastRootMotionDelta` exposes the last frame's delta.

**Animation events:** clip events (property and bone clips) call a method by name on every enabled Behavior of the GameObject. Supported signatures: `void M()`, `M(string)`, `M(float)`, `M(int)`, `M(bool)`, `M(AnimationEvent)`. Events at time 0 fire on state entry. In a blend tree, events come from the highest-weight motion.

Animation clips are imported automatically from 3D model files (FBX, DAE recommended; see [10 — Model Import](10_Model_Import_And_Assets.md)) and stored as `.boneanim` files. The `Animator` component is auto-created during model import when animations are detected.

**Editor preview:** The Animation panel can drive `CurrentBonePose` and refresh Scene View without Play mode. Call `Play(stateName)` or use the panel transport controls.

---

## DialogueRunner

Component that walks a `DialogueTree` asset, publishing events via the `EventBus` for UI display. Supports text subtitles, voice line audio, or both simultaneously.

**Inspector:** Shows name, mode, voice volume, auto-advance, and a node summary. Use **Open Dialogue Editor** for the full node list, choices, variables, and voice clip paths (separate editor window).

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Mode` | `DialogueMode` | `TextAndVoice` | Presentation mode: `TextOnly`, `VoiceOnly`, or `TextAndVoice` |
| `VoiceVolume` | `float` | `1.0` | Volume for voice line playback (0-1) |
| `AutoAdvanceOnVoiceEnd` | `bool` | `true` | Auto-advance to next node when voice clip finishes |

**Read-only runtime properties:**
- `IsRunning` — whether dialogue is currently active
- `IsWaitingForInput` — whether the runner is waiting for player input (advance or choice selection)
- `CurrentNode` — the current `DialogueNode` being displayed
- `IsVoicePlaying` — whether a voice clip is currently playing

**Methods:**
- `StartDialogue()` — begin the dialogue from the tree's start node
- `StartDialogue(DialogueTree tree)` — set a tree and begin
- `StopDialogue()` — immediately end the dialogue
- `Advance()` — advance to the next node (for dialogue lines waiting for input)
- `SelectChoice(int index)` — select a choice by index (for choice nodes)
- `StopVoice()` — stop the currently playing voice clip

### DialogueTree Asset

A graph of `DialogueNode` objects representing a conversation flow.

| Property | Type | Description |
|----------|------|-------------|
| `Name` | `string` | Display name of the dialogue tree |
| `StartNodeId` | `string` | ID of the entry node |
| `Nodes` | `List<DialogueNode>` | All nodes in the tree |

### DialogueNode

| Property | Type | Description |
|----------|------|-------------|
| `Id` | `string` | Unique node identifier |
| `Type` | `DialogueNodeType` | Node type (see below) |
| `Speaker` | `string` | Speaker name for dialogue lines |
| `Text` | `string` | Dialogue text content |
| `Duration` | `float` | Auto-advance duration (0 = wait for input) |
| `VoiceClipPath` | `string` | Path to voice audio file (`.wav`, `.mp3`, `.ogg`) |
| `Choices` | `List<DialogueChoice>` | Available choices (for Choice nodes) |
| `BranchVariable` / `BranchValue` | `string` | Variable condition (for Branch nodes) |
| `TrueNextId` / `FalseNextId` | `string` | Conditional next nodes (for Branch nodes) |
| `NextNodeId` | `string` | Next node for linear flow |
| `Actions` | `List<VariableAction>` | Variable assignments executed on node entry |

**Node Types:**

| Type | Description |
|------|-------------|
| `Dialogue` | Displays speaker text (and optionally plays a voice clip) |
| `Choice` | Presents player choices with optional conditions |
| `Branch` | Checks a variable and routes to true/false paths |
| `Start` | Entry point of the dialogue tree |
| `End` | Terminates the dialogue |

**Events published via EventBus:**

| Event | When |
|-------|------|
| `DialogueStartedEvent` | Dialogue begins (`TreeName`) |
| `DialogueLineEvent` | A dialogue line is shown (`Speaker`, `Text`, `Duration`, `VoiceClipPath`, `ShowText`, `PlayVoice`) |
| `DialogueChoiceEvent` | Choices are presented (`Options`, `NodeId`) |
| `DialogueEndedEvent` | Dialogue ends (`TreeName`) |

### Dialogue Modes

| Mode | Text Subtitles | Voice Audio |
|------|----------------|-------------|
| `TextOnly` | Shown | Not played |
| `VoiceOnly` | Hidden | Played |
| `TextAndVoice` | Shown | Played |

When `AutoAdvanceOnVoiceEnd` is enabled and a voice clip is playing, the runner automatically advances to the next node when the clip finishes instead of waiting for manual input.

---

## BehaviorTreeRunner

Component that ticks a `BehaviorTree` asset each frame to drive AI behavior. Each agent has its own `Blackboard` for sharing data between tree nodes.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `IsRunning` | `bool` | `true` | Whether the tree is actively ticking |
| `TickInterval` | `float` | `0` | Seconds between ticks (0 = every frame) |

**Read-only runtime properties:**
- `Tree` — the `BehaviorTree` asset being executed
- `Blackboard` — per-agent key-value data store
- `LastStatus` — result of the last tick (`Running`, `Success`, or `Failure`)

**Events:**
- `OnTick` — `Action<BTStatus>` fired after each tick with the result status

**Methods:**
- `Restart()` — reset the tree and begin from scratch
- `SetBlackboardValue<T>(key, value)` — set a blackboard value (convenience)
- `GetBlackboardValue<T>(key, default)` — get a blackboard value (convenience)

**Lifecycle:**
- `Start()` — initializes the blackboard with a `"Self"` key pointing to the owning `GameObject`
- `Update()` — ticks the tree (respecting `TickInterval`); when the tree completes (Success or Failure), it is automatically reset for the next tick

### BehaviorTree Asset

A root node that can be ticked each frame. Returns `BTStatus` (Running, Success, Failure).

**Builder helpers:**
```csharp
var tree = BehaviorTree.Sequence("Patrol", 
    new WaitNode(2f),
    new ActionNode("Move", (bb, dt) => { /* move logic */ return BTStatus.Success; })
);
```

### BTNode Types

**Composite Nodes** (have multiple children):

| Node | Behavior |
|------|----------|
| `SelectorNode` | Ticks children left-to-right. Succeeds on first child success. Fails if all children fail. (OR logic) |
| `SequenceNode` | Ticks children left-to-right. Fails on first child failure. Succeeds if all children succeed. (AND logic) |
| `ParallelNode` | Ticks all children every frame. Succeeds when `RequiredSuccesses` children succeed. Fails when success becomes impossible. |

**Decorator Nodes** (wrap a single child):

| Node | Behavior |
|------|----------|
| `InverterNode` | Inverts the child's result (Success ↔ Failure) |
| `RepeaterNode` | Repeats the child N times (`Count`), or forever if `Count < 0` |
| `SucceederNode` | Always returns Success regardless of child result (unless Running) |

**Leaf Nodes** (no children):

| Node | Behavior |
|------|----------|
| `ActionNode` | Executes a `Func<Blackboard, float, BTStatus>` delegate |
| `ConditionNode` | Checks a `Func<Blackboard, bool>` predicate — returns Success if true, Failure if false |
| `WaitNode` | Waits for `Duration` seconds then succeeds |

### Blackboard

Per-agent key-value data store for sharing state between behavior tree nodes.

| Method | Description |
|--------|-------------|
| `Set<T>(key, value)` | Store a value |
| `Get<T>(key, default)` | Retrieve a value (returns default if missing or wrong type) |
| `Has(key)` | Check if a key exists |
| `Remove(key)` | Remove a key |
| `Clear()` | Remove all entries |
| `GetFloat/GetInt/GetBool/GetString/GetVector3` | Typed convenience helpers |
| `Keys` | Enumerate all keys |
| `Count` | Number of entries |

**Script example:**
```csharp
public class EnemyAI : Behavior
{
    public override void Start()
    {
        var runner = GetComponent<BehaviorTreeRunner>();
        runner.Blackboard.Set("PatrolSpeed", 3.5f);
        runner.Blackboard.Set("Target", (GameObject?)null);

        var tree = BehaviorTree.Selector("Root",
            new SequenceNode { Name = "Attack", Children = {
                new ConditionNode("HasTarget", bb => bb.Get<GameObject?>("Target") != null),
                new ActionNode("Chase", (bb, dt) => { /* chase logic */ return BTStatus.Running; })
            }},
            new SequenceNode { Name = "Patrol", Children = {
                new ActionNode("Wander", (bb, dt) => { /* patrol logic */ return BTStatus.Running; }),
                new WaitNode(2f)
            }}
        );
        runner.Tree = tree;
    }
}
```

---

## TimelinePlayer

Component that plays a `TimelineAsset` for cutscenes and scripted sequences. Controls playback (play, pause, seek, speed) and processes multiple track types each frame.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `PlayOnAwake` | `bool` | `false` | Start playback automatically when entering play mode |
| `Speed` | `float` | `1.0` | Playback speed multiplier |

**Read-only runtime properties:**
- `Timeline` — the `TimelineAsset` being played
- `CurrentTime` — current playback position (seconds)
- `IsPlaying` — whether the timeline is actively playing
- `IsFinished` — whether the timeline has reached the end (non-looping only)

**Events:**
- `OnComplete` — `Action` fired when playback finishes

**Methods:**
- `Play()` — start or resume playback
- `Pause()` — pause playback
- `Stop()` — stop playback and reset to time 0 (restores all activation changes)
- `Seek(float time)` — jump to a specific time

### TimelineAsset

An ordered list of tracks, each containing clips on a shared time ruler.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Name` | `string` | `"New Timeline"` | Display name |
| `Duration` | `float` | `10` | Total duration in seconds |
| `Loop` | `bool` | `false` | Whether the timeline loops |
| `Tracks` | `List<TimelineTrack>` | `[]` | Ordered list of tracks |

### TimelineTrack

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Name` | `string` | `"Track"` | Track display name |
| `Type` | `TrackType` | `Animation` | Track type (see below) |
| `Muted` | `bool` | `false` | Muted tracks are skipped during playback |
| `Clips` | `List<TimelineClip>` | `[]` | Clips on this track |

### TimelineClip

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `StartTime` | `float` | `0` | Start time in seconds |
| `Duration` | `float` | `1` | Duration in seconds |
| `BlendIn` | `float` | `0` | Crossfade-in duration |
| `BlendOut` | `float` | `0` | Crossfade-out duration |
| `Speed` | `float` | `1` | Playback speed multiplier |
| `AssetPath` | `string` | `""` | Animation/audio file path |
| `TargetName` | `string` | `""` | Target GameObject name |
| `EventName` | `string` | `""` | Event name for event tracks |
| `EventData` | `string` | `""` | String payload for events |

### Track Types

| Type | Runtime Behavior |
|------|-----------------|
| **Animation** | Finds the `Animator` on the target GameObject and calls `Play(assetPath)` for each active clip |
| **Camera** | Enables/disables target camera GameObjects based on clip time ranges (for camera cuts) |
| **Audio** | Plays audio files via `AudioBackend.Play()` when clips start; stops them when clips end or the timeline stops/loops |
| **Activation** | Enables target GameObjects during clip time ranges, disables them outside. Original states are restored on `Stop()` |
| **Event** | Publishes `TimelineEventFired` events via EventBus when the playhead crosses a clip's start time (fires once per playthrough) |

**Script example:**
```csharp
var player = GetComponent<TimelinePlayer>();
var timeline = new TimelineAsset { Name = "Intro Cutscene", Duration = 15f };

var camTrack = timeline.AddTrack("Camera Switches", TrackType.Camera);
camTrack.Clips.Add(new TimelineClip { StartTime = 0f, Duration = 5f, TargetName = "CinematicCam1" });
camTrack.Clips.Add(new TimelineClip { StartTime = 5f, Duration = 10f, TargetName = "CinematicCam2" });

var audioTrack = timeline.AddTrack("Music", TrackType.Audio);
audioTrack.Clips.Add(new TimelineClip { StartTime = 0f, Duration = 15f, AssetPath = "Assets/Audio/intro.wav" });

player.Timeline = timeline;
player.Play();
player.OnComplete += () => LogInfo("Cutscene finished!");
```

---

## Decal

Decal projection component for rendering textures onto surfaces.

| Property       | Type               | Default          | Description                              |
|----------------|--------------------|------------------|------------------------------------------|
| `TexturePath`  | `string`           | `""`             | Path to the decal texture image          |
| `Width`        | `float`            | `1.0`            | Decal width in world units               |
| `Height`       | `float`            | `1.0`            | Decal height in world units              |
| `Depth`        | `float`            | `0.5`            | Projection depth (z-fighting offset)     |
| `Color`        | `Vector4`          | `(1,1,1,1)`      | Decal tint color (RGBA)                  |
| `Opacity`      | `float`            | `1.0`            | Base opacity (0-1)                       |
| `Projection`   | `DecalProjection`  | `Forward`        | Projection axis: `Forward`, `Up`, `Down` |
| `AngleFade`    | `float`            | `60`             | Fade angle for steep surfaces (degrees)  |
| `Lifetime`     | `float`            | `0`              | Auto-destroy after N seconds (0 = infinite) |
| `FadeOutTime`  | `float`            | `1.0`            | Fade-out duration at end of lifetime     |
| `Projected`    | `bool`             | `true`           | Project onto scene depth (wraps over uneven geometry); off = legacy flat quad |

The draw path applies **Color**, **Opacity**, lifetime **fade-out** (`EffectiveOpacity`), and **AngleFade** each frame. Projected decals fade by the angle between the receiving surface and the projection axis; legacy quads fade against the camera. Decal textures are loaded once per path and shared (`TexturePathCache`).

**Projection modes:**
- **Forward** — box `Width × Height × Depth` along -Z (for walls)
- **Up** — box projecting onto surfaces facing +Y (for floors/ground)
- **Down** — box projecting onto surfaces facing -Y (for ceilings)

Projected decals need a texture-backed scene target (deferred, or forward with post-processing); otherwise the flat quad is drawn.

**Script spawning:**
```csharp
Decal.Spawn(hitPoint, hitNormal, "Assets/Textures/bullethole.png", width: 0.5f, height: 0.5f, lifetime: 10f);
```

**Requires:** MeshFilter, MeshRenderer (auto-added via `[Require]`)

---

## NavMeshAgent

Navigation mesh agent component with A* pathfinding on baked navigation meshes.

| Property          | Type    | Default | Description                              |
|-------------------|---------|---------|------------------------------------------|
| `Speed`           | `float` | `3.5`   | Movement speed (units/sec)               |
| `AngularSpeed`    | `float` | `360`   | Rotation speed (degrees/sec)             |
| `Acceleration`    | `float` | `8`     | Acceleration rate                        |
| `StoppingDistance` | `float`| `0.5`   | Distance at which the agent stops        |
| `Height`          | `float` | `2`     | Agent height                             |
| `Radius`          | `float` | `0.5`   | Agent radius                             |
| `AvoidanceRadius` | `float` | `1`     | Inter-agent avoidance radius             |
| `AutoBraking`     | `bool`  | `true`  | Slow down when approaching destination   |
| `SnapToNavMesh`   | `bool`  | `true`  | Follow navmesh surface height            |
| `AutoRepath`      | `bool`  | `true`  | Re-compute path when stuck               |
| `RepathInterval`  | `float` | `1`     | Seconds between auto-repaths             |
| `AreaMask`        | `int`   | `-1`    | Walkable area mask (all areas)           |

**Read-only runtime state:**
- `Status` — `Idle`, `Moving`, `Reached`, or `PathNotFound`
- `HasPath` / `PathPending` / `RemainingDistance` / `Velocity` / `CurrentSpeed`
- `PathPending` is true only while `SetDestination` is inside `NavMesh.FindPath`. The search is synchronous, so the flag is clear again before the call returns
- `Path` — current waypoint list (for debug drawing)
- `IsOnOffMeshLink` — true while walking the straight segment of an `OffMeshLink` (height snapping is paused)

The agent reads and writes its **world** position (`Transform.WorldPosition`), so parented agents work. With `AutoRepath`, it also repaths (at most every 0.2 s) when an obstacle changes the carved area or the NavMesh is re-baked.

**Events:**
- `OnPathComplete` — fired when destination is reached or pathfinding fails

**Key methods:**
- `SetDestination(Vector3)` — navigate to a world position using A*
- `MoveTo(GameObject)` — navigate toward another object
- `Warp(Vector3)` — teleport to a position (snaps to NavMesh)
- `ClearPath()` / `Stop()` / `Resume()`

**NavMesh static API:**
```csharp
NavMesh.Bake();                                    // Bake from scene geometry (agent height/radius)
await NavMesh.BakeAsync(h, r, maxSlope);           // Same bake, heavy processing on a worker task (Task<bool>)
NavMesh.BakeFromScene();                           // Uses the first NavMeshAgent Radius/Height
await NavMesh.BakeFromSceneAsync();                // Async variant
NavMesh.EnsureBaked();                             // Bake if nothing is baked yet
NavMesh.FindPath(start, end);                      // A* + funnel smoothing (endpoints projected onto the mesh)
NavMesh.SamplePosition(pos, out hit);              // Closest point on NavMesh
NavMesh.SampleHeight(pos, out y);                  // Surface height at XZ
NavMesh.Raycast(origin, dir, maxDist, out hit);    // Raycast against NavMesh
NavMesh.IsTriangleBlocked(tri);                    // Carved by a NavMeshObstacle?
NavMesh.UpdateCarving();                           // Re-evaluate moved obstacles now (FindPath does this too)
// Also: IsBaking, DataVersion, CarvingVersion, BlockedTriangleCount, Obstacles, OffMeshLinks, WeldEpsilon (0.01)
```

**How baking works:**
- **Welding & adjacency** — vertices closer than `NavMesh.WeldEpsilon` (spatial hash) are merged, so separately meshed floors that share an edge position connect. Edges that are collinear and overlap (T-junctions, e.g. a 2 m strip against the middle of a 10 m floor edge) are linked too. Adjacency, portals and an XZ bucket grid are built once per bake and cached; `FindPath` never rebuilds them.
- **Ceiling clearance** — walkable triangles are subdivided into small cells (about half the agent radius, coarser if a scene would exceed ~262k cells). A cell is dropped when a box-like collider overlaps the column from 0.1 m above the surface up to the agent height, or an upward physics raycast hits a mesh/capsule collider inside it. Triggers, the surface's own non-mesh colliders, and moving actors (NavMeshAgent, NavMeshObstacle, non-kinematic Rigidbody, CharacterController) are ignored.
- **Wall clearance (approximate erosion)** — a cell is dropped when its centroid lies within the agent radius of an open edge of the walkable area (mesh border, clearance hole) or of an edge of a steep (non-walkable) source triangle. Accuracy is about ± half a cell; narrow ledges smaller than the radius disappear. If erosion would remove everything, it is skipped with a warning. Surviving cells are merged back into triangles of at most max(2 m, 4 × radius).
- **Closest triangle** — path endpoints resolve to the true closest point on a triangle (grid ring search). Surfaces between 0.3 m above and agent height + 0.3 m below the point are preferred, so a point standing on a floor picks the floor rather than a nearer ramp or platform overhead.
- **Smoothing** — the A* triangle corridor is string-pulled with the simple stupid funnel algorithm, then corners with direct line of sight on the mesh are dropped. An open area gives a two-point path; corners hug obstacles at about the agent radius.
- **`BakeAsync`** — scene geometry and physics clearance queries run synchronously on the calling (main) thread, because the physics world is not thread-safe. Welding, adjacency, erosion and the grid run on a worker task. The finished mesh replaces the old one atomically, and queries keep using the old mesh until then. A later `Bake`, `BakeAsync` or `Clear` supersedes a pending result, which then returns `false`.
- Objects with `NavMeshAgent` or `NavMeshObstacle` (and their children) are not baked as walkable geometry. Vertical steps between separate surfaces are not auto-connected; use an `OffMeshLink`.

---

## NavMeshObstacle

Dynamic obstacle that carves the baked NavMesh without a re-bake. Triangles overlapping the obstacle's world-space shape (grown by the baked agent radius, and extended downward by the baked agent height) are blocked for pathfinding. Carving blocks whole NavMesh triangles, so the carved area can be up to one triangle (≤ max(2 m, 4 × radius)) larger than the shape. Moving, rotating or resizing the obstacle re-evaluates only its own triangles on the next path query or `NavMesh.UpdateCarving()`.

| Property | Type                   | Default     | Description                                   |
|----------|------------------------|-------------|-----------------------------------------------|
| `Shape`  | `NavMeshObstacleShape` | `Box`       | `Box` (oriented box) or `Capsule` (upright cylinder footprint) |
| `Center` | `Vector3`              | `(0, 0, 0)` | Local center                                  |
| `Size`   | `Vector3`              | `(1, 1, 1)` | Box size (local units)                        |
| `Radius` | `float`                | `0.5`       | Capsule radius (local units)                  |
| `Height` | `float`                | `2`         | Capsule height (local units)                  |

- `CarvedTriangleCount` — triangles currently blocked by this obstacle
- A path's destination inside a carved area resolves to the closest unblocked triangle. A start inside one is allowed, so agents can walk out
- Carving affects `FindPath` / agents only; `SamplePosition` / `SampleHeight` still see the full mesh

---

## OffMeshLink

Connects two NavMesh locations that walkable triangles do not join, such as jumps, drops, gaps and ladders. A* treats the link as an extra graph edge between the triangles nearest each endpoint (within max(1 m, agent height)). Agents traverse it in a straight line, with `IsOnOffMeshLink` true and height snapping paused.

| Property        | Type      | Default     | Description                                     |
|-----------------|-----------|-------------|-------------------------------------------------|
| `StartPoint`    | `Vector3` | `(0, 0, 0)` | Local start point                               |
| `EndPoint`      | `Vector3` | `(0, 0, 2)` | Local end point                                 |
| `Bidirectional` | `bool`    | `true`      | Allow traversal End → Start too                 |
| `CostOverride`  | `float`   | `-1`        | Traversal cost; ≤ 0 uses the endpoint distance  |
| `Activated`     | `bool`    | `true`      | Disable without removing the component          |

- `WorldStart` / `WorldEnd` — endpoint positions in world space
- Moving the GameObject or editing the properties takes effect on the next path query

---

## VegetationPainter

Vegetation painter component for GPU-instanced grass, rocks, and debris placement on terrain surfaces.

| Property              | Type             | Default              | Description                          |
|-----------------------|------------------|----------------------|--------------------------------------|
| `ActiveType`          | `VegetationType` | `Grass`              | Type: `Grass`, `Rock`, `Debris`, `Custom` |
| `BrushRadius`         | `float`          | `5`                  | Paint brush radius (world units)     |
| `Density`             | `float`          | `10`                 | Instances per unit area              |
| `MinScale`            | `float`          | `0.5`                | Minimum random scale                 |
| `MaxScale`            | `float`          | `1.5`                | Maximum random scale                 |
| `RandomRotation`      | `bool`           | `true`               | Apply random Y-axis rotation         |
| `GrassHeight`         | `float`          | `1.0`                | Grass blade height                   |
| `GrassWidth`          | `float`          | `0.4`                | Grass blade width                    |
| `GrassBaseColor`      | `Vector3`        | `(0.2, 0.5, 0.15)`  | Grass base color (RGB)               |
| `GrassTipColor`       | `Vector3`        | `(0.4, 0.7, 0.2)`   | Grass tip color (RGB)                |
| `WindStrength`        | `float`          | `0.5`                | Wind sway intensity                  |
| `FadeStartDistance`   | `float`          | `30`                 | LOD fade start distance              |
| `FadeEndDistance`     | `float`          | `50`                 | LOD fade end distance (cull beyond)  |
| `CustomMeshPath`      | `string`         | `""`                 | Custom 3D model or texture path      |
| `TexturePath`         | `string`         | `""`                 | Explicit override texture path for grass cutout rendering |
| `ModelExclusionRadius`| `float`          | `2`                  | Exclusion zone around existing models|
| `IsWaterPlant`        | `bool`           | `false`              | Only spawn in water areas            |

**Key methods:**
- `Paint(center, radius, terrain)` — scatter vegetation instances
- `Erase(center, radius)` — remove instances within radius
- `BuildOnTerrain()` — auto-populate entire terrain with chunked grass
- `ClearAll()` — remove all vegetation

**Features:**
- **Chunked rendering** — merged meshes per spatial chunk (one draw call per chunk)
- **Distance culling** — chunks beyond `FadeEndDistance` are automatically hidden (planet patches use 3D world-distance culling)
- **Model exclusion** — grass avoids spawning near placed 3D models
- **Custom meshes** — load 3D models or billboard textures as vegetation type
- **Water-aware** — optionally restrict placement to underwater areas
- **Planet patch support** — `BuildOnPlanetPatch(...)` aligns blades to planet terrain slope with radial-safe grounding
- **Cutout safety** — grass materials force alpha-cutout; failed texture decode falls back to a generated cutout blade texture (prevents opaque card planes)

---

## SpriteRenderer

Draws a 2D sprite on an XY quad through auto-added `MeshFilter` + `MeshRenderer`. Use with `Camera2D` (orthographic). Engine cameras look down **−Z**, so place the camera on **+Z** looking at the XY plane. Empty `SpritePath` draws a tinted untextured quad.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `SpritePath` | `string` | `""` | Texture file (project-relative or absolute) |
| `Color` | `Color` | White | Tint |
| `Flip` | `SpriteFlip` | None | Flip X / Y |
| `UVX/UVY/UVWidth/UVHeight` | `float` | 0,0,1,1 | Atlas region |
| `PixelsPerUnit` | `float` | 100 | Texture pixels per world unit |
| `SortingOrder` | `int` | 0 | Small Z bias for overlap |
| `Opacity` | `float` | 1 | Alpha |
| `Billboard` | `bool` | false | Yaw toward the main camera |

`SpriteAnimator` (`[Require(SpriteRenderer)]`, category **2D**) advances UV frames from a spritesheet grid using `Time.deltaTime`. Inspector **Columns / Rows / TotalFrames**, named clips (persisted as `ClipsJson`), and SpriteRenderer atlas-slice controls set UV rects from columns×rows. **Apply atlas slice**, **Add / update clip** and **Remove clip** (pick a clip in the dropdown) are undoable with Ctrl+Z.

Sprite and tilemap images default to **Point** filtering, **Clamp** and no mipmaps until you save texture import settings for that image (see [08 — Texture Import Settings](08_Materials_And_Textures.md#texture-import-settings)).

## BoxCollider2D / CircleCollider2D / Rigidbody2D

XY-plane collision stepped by `Physics2D` during FixedUpdate. Honors `Time` pause/timeScale and physics layers/matrix. Collides with other `Collider2D`s and `Tilemap` cells flagged `HasCollision`.

- `Collider2D` (base): `OffsetX`, `OffsetY` (rotated with the object, not scaled), `IsTrigger`; shapes use the world position, world Z rotation and lossy scale.
- `BoxCollider2D`: `SizeX`, `SizeY` (oriented box when rotated off 90° steps). `CircleCollider2D`: `Radius`. `CapsuleCollider2D`: `SizeX`, `SizeY`, `Direction` (Vertical/Horizontal). `PolygonCollider2D`: `Points` (`"x,y;x,y;…"`, convex hull used). `EdgeCollider2D`: `Points` (open polyline), `EdgeRadius`.
- `Rigidbody2D`: `GravityScale`, `UseGravity`, `IsKinematic`, `Drag`, `Mass`, `CollisionLayerMask`, `FreezeRotation` (default **on**), `AngularDrag`; runtime `Velocity`/`VelocityX`/`VelocityY`, `AngularVelocity` (deg/s), `Rotation`, `Position`, `Inertia`, `AddForce`, `AddImpulse`, `AddTorque`, `AddAngularImpulse`, `AddForceAtPosition`, `AddImpulseAtPosition`, `GetPointVelocity`, `IsGrounded`, `IsTouchingCeiling`, `IsTouchingWall`. Adds a `BoxCollider2D` only when the object has no `Collider2D`.
- `PhysicsMaterial2D`: `Friction` (0.4), `Bounciness` (0) for every collider on its GameObject; without any material contacts are frictionless and inelastic as before.
- Joints (`Joint2D` base: `ConnectedBodyPath`, `AnchorX/Y`, `ConnectedAnchorX/Y`, `AutoConfigureConnectedAnchor`, `EnableCollision`, `BreakForce`, `BreakTorque`, event `OnJointBreak`, `IJointBreak2DHandler`): `DistanceJoint2D` (`Distance`, `AutoConfigureDistance`, `MaxDistanceOnly`), `HingeJoint2D` (`UseLimits`, `LowerAngle`, `UpperAngle`, `UseMotor`, `MotorSpeed`, `MaxMotorTorque`), `SpringJoint2D` (`Distance`, `Frequency`, `DampingRatio`), `FixedJoint2D`. See [07 — 2D joints](07_Physics_And_Collision.md#2d-joints).
- Callbacks: `OnCollisionEnter2D/Stay2D/Exit2D(Collision2D)`, `OnTriggerEnter2D/Stay2D/Exit2D(Collider2D)`. Queries: `Physics2D.Raycast`, `RaycastAll`, `OverlapBox`, `OverlapCircle`. See [07 — 2D physics](07_Physics_And_Collision.md#2d-physics-xy-plane).

---

## Camera2D

2D camera helper that configures a Camera for orthographic 2D rendering with follow, zoom, bounds, pixel-perfect snapping, and camera shake.

| Property          | Type      | Default          | Description                          |
|-------------------|-----------|------------------|--------------------------------------|
| `PixelPerfect`    | `bool`    | `false`          | Snap to nearest pixel for crisp 2D   |
| `PixelsPerUnit`   | `float`   | `100`            | Pixels per world unit                |
| `ReferenceHeight` | `int`     | `1080`           | Reference screen height              |
| `Zoom`            | `float`   | `1`              | Zoom level (1 = default)             |
| `FollowTargetName`| `string`  | `""`             | Name of GameObject to follow         |
| `SmoothSpeed`     | `float`   | `5`              | Follow smoothing (0 = instant)       |
| `FollowOffset`    | `Vector3` | `(0, 0, 10)`    | Offset from follow target            |
| `UseBounds`       | `bool`    | `false`          | Enable camera bounds clamping        |
| `BoundsMinX/MaxX` | `float`   | `±100`           | Horizontal camera bounds             |
| `BoundsMinY/MaxY` | `float`   | `±100`           | Vertical camera bounds               |

**Methods:**
- `Shake(intensity, duration)` — trigger camera shake effect
- `ScreenToWorld(screenX, screenY, screenW, screenH)` — convert screen to world coordinates

**Requires:** Camera (auto-added via `[Require]`)

---

## Tilemap

2D tilemap component for grid-based level design with sparse storage, collision, and tileset UV mapping.

| Property         | Type      | Default   | Description                          |
|------------------|-----------|-----------|--------------------------------------|
| `CellSize`       | `float`   | `1`       | World-space size of each cell        |
| `Width`          | `int`     | `32`      | Grid width in cells                  |
| `Height`         | `int`     | `32`      | Grid height in cells                 |
| `SortingLayer`   | `string`  | `"Default"` | Sorting layer name                 |
| `SortingOrder`   | `int`     | `0`       | Order within the sorting layer       |
| `TilesetPath`    | `string`  | `""`      | Path to tileset texture atlas        |
| `TilesetColumns` | `int`     | `16`      | Columns in the tileset texture       |
| `TilesetRows`    | `int`     | `16`      | Rows in the tileset texture          |
| `TintColor`      | `Color`   | `White`   | Tint color for the entire tilemap    |

**Key methods:**
- `SetTile(x, y, tileId, color, collision)` — place a tile
- `GetTile(x, y)` — read a tile
- `ClearTile(x, y)` / `ClearAll()` — remove tiles
- `FillRect(x, y, w, h, tileId)` — fill a rectangular region
- `GridToWorld(x, y)` / `WorldToGrid(x, y)` — coordinate conversion
- `HasCollisionAt(x, y)` — check collision flag
- `CheckCollision(minX, minY, maxX, maxY)` — AABB collision query

**Features:**
- **Sparse storage** — only non-empty tiles consume memory
- **Per-tile collision** — flag tiles for 2D physics collision
- **Tileset UV mapping** — supports texture atlases with spacing and margins
- **Flip and rotation** — per-tile sprite flipping and 90-degree rotation
- **Combined mesh** — non-empty tiles rebuild one XY mesh on `MeshFilter` / `MeshRenderer`
- **Scene persist** — tiles round-trip through the `TilesData` string
- **Editor painting** — the Tilemap Inspector has a tile palette, Brush / Eraser / Box / Picker tools, a collision toggle, and undoable Clear / Fill All / Resize. See [02 — Tilemap painting](02_Editor_Guide.md#tilemap-painting). Helpers: `TryGetTile`, `InBounds`, batch `ApplyTiles`.

---

## IKConstraint

Inverse kinematics constraint component that overrides animated bone poses in `LateUpdate`.

| Property        | Type      | Default      | Description                          |
|-----------------|-----------|--------------|--------------------------------------|
| `Mode`          | `IKMode`  | `TwoBone`    | IK type: `TwoBone`, `LookAt`, `FABRIK` |
| `TargetName`    | `string`  | `""`         | Name of the target GameObject        |
| `PoleTargetName`| `string`  | `""`         | Pole target for bend direction (TwoBone) |
| `RootBoneName`  | `string`  | `""`         | Root bone (e.g., "UpperArm")         |
| `MidBoneName`   | `string`  | `""`         | Mid bone (e.g., "Forearm")           |
| `TipBoneName`   | `string`  | `""`         | Tip bone (e.g., "Hand")              |
| `Weight`        | `float`   | `1`          | Blend weight (0 = no IK, 1 = full)  |
| `MaxAngle`      | `float`   | `90`         | Maximum look-at angle (LookAt mode)  |
| `ChainLength`   | `int`     | `4`          | Number of joints (FABRIK mode)       |
| `Iterations`    | `int`     | `10`         | FABRIK solver iterations             |
| `Tolerance`     | `float`   | `0.01`       | Convergence tolerance                |

**IK Modes:**
- **TwoBone** — arm/leg IK with 3 joints (upper, mid, tip) and pole target for bend direction
- **LookAt** — rotate toward a target (head tracking, turrets) with angle clamping
- **FABRIK** — Forward And Backward Reaching IK for multi-joint chains (tails, spines, tentacles)

---

## RigidbodyPlayer

Physics-based player movement using Rigidbody dynamics (momentum, sliding, inertia). Drop-in alternative to `PlayerMovement` for a heavier, more physical feel.

| Property            | Type      | Default          | Description                          |
|---------------------|-----------|------------------|--------------------------------------|
| `MoveForce`         | `float`   | `50`             | Movement force                       |
| `MaxSpeed`          | `float`   | `7`              | Maximum horizontal speed             |
| `SprintMultiplier`  | `float`   | `1.75`           | Sprint speed multiplier              |
| `JumpImpulse`       | `float`   | `5`              | Jump impulse force                   |
| `AirControlFactor`  | `float`   | `0.3`            | Air control (0 = none, 1 = full)     |
| `GroundDrag`        | `float`   | `5`              | Ground friction                      |
| `AirDrag`           | `float`   | `0.5`            | Air resistance                       |
| `SwimForce`         | `float`   | `30`             | Swimming movement force              |
| `SwimMaxSpeed`      | `float`   | `4.5`            | Max speed while diving               |
| `SwimVerticalSpeed` | `float`   | `8`              | Dive / surface radial speed          |
| `SwimDrag`          | `float`   | `3.2`            | Underwater drag                      |
| `PlanetSurfaceSwimSpeed` | `float` | `6.5`         | Max tangent speed while floating on the waterline |
| `LookSensitivity`   | `float`   | `90`             | Mouse look speed                     |
| `FirstPerson`       | `bool`    | `true`           | First-person camera mode             |
| `FirstPersonOffset` | `Vector3` | `(0, 1.7, 0)`    | First-person camera offset           |
| `ThirdPersonOffset` | `Vector3` | `(0, 1.7, -3.5)` | Third-person camera offset           |
| `CameraFollowLerp`  | `float`   | `12`             | Third-person camera smoothing        |
| `CameraUpSmoothing` | `float`   | `10`             | How fast camera `WorldUp` follows local planet up |
| `RotateBodyWithLook`| `bool`    | `true`           | Body follows look yaw                |
| `TurnBodyWhileMoving`| `bool`   | `false`          | Rotate body only while moving        |
| `JumpBufferSeconds` | `float`   | `0.12`           | Jump input buffer                    |
| `PreserveCameraLocalPosition` | `bool` | `false` | In first-person with a nested camera, keep the scene-authored local position instead of overwriting from `FirstPersonOffset` each frame |
| `AvoidCameraGroundClip` | `bool` | `true` | Pull first/third-person camera away from ground obstructions |
| `AllowMove` / `AllowLook` / `AllowJump` / `AllowSprint` / `AllowBodyFacing` | `bool` | all `true` | Gameplay gates — survival/UI scripts can disable motor input without removing the component |
| `ExternalSpeedMultiplier` | `float` | `1` | Runtime speed scale (not serialized) |

**Runtime helpers:** `BodyScale()` scales move/jump to capsule height (~1.8 m human baseline). Disables a leftover `CharacterController` on the same object. Sets `Rigidbody.Bounciness = 0` on start.

**Features:**
- **Swimming** — flat-world swim via `Rigidbody` underwater state; **planet swim** via `SwimOnPlanet()` when `TryGetWaterColumn` hits a basin. Surface float (head/camera dry), **Ctrl** dive, **Space** rise, release Ctrl to hover. Underwater post only after the head is ≥ **0.30 m** under the water table
- **Momentum-based** — natural sliding, pushing, and inertia
- **Planet movement** — tangent-basis movement projected onto the local surface plane with **`PlanetSurfaceFrame`** parallel transport (stable WASD/camera away from spawn); **`StepSurfaceHorizontal`** sub-steps into cliffs and slides along sheer faces; **`MoveGroundedOnPlanet`** + landmark **`TryStepOntoLandmark`** for building floors and door sills on the crust
- **Planet jumping** — jump impulse applied along `Rigidbody.LocalUp`
- **Density grounding on planets** — `ResolveDensityPenetration`, short `SpherecastGameplay` / `RaycastDensityGameplay` along `-LocalUp` for cave floors/ceilings; outer crust uses **surface mode** + `SampleStandWorldRadius`
- **Heightfield body/camera clearance** — `ResolveDigWallCapsule`, `HeightfieldGap`, `ResolveHeightfieldEyeClearance`; `InvalidateCollisionCache()` after sculpt edits
- **Camera up alignment** — writes smoothed local up into `Camera.WorldUp`
- **Camera modes** — first-person and third-person with smooth follow
- **Pole stability** — avoids pole-only movement mode toggles that can flip controls
- **Jump buffering** — responsive jump input

**Requires:** Rigidbody, CapsuleCollider (auto-added via `[Require]`)

---

## PlanetPlayerSpawner

Play-mode helper that creates or reuses a `RigidbodyPlayer` on `PlanetTerrain` at press-Play.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `PlayerObjectName` | `string` | `"Player"` | Name of the spawned/reused player GameObject |
| `SpawnOnStart` | `bool` | `true` | Spawn when Play begins |
| `ReuseExistingPlayer` | `bool` | `true` | Reuse a scene object with the same name if present |
| `CreateBodyMesh` | `bool` | `true` | Add a simple capsule body mesh for debugging |
| `CreateCameraChild` | `bool` | `true` | Add a child Camera if none exists |
| `EnsurePlanetCollider` | `bool` | `true` | Add `PlanetCollider` to the planet if missing |
| `EnsureSunLight` | `bool` | `true` | Create a directional light if the scene has none |
| `UseLatitudeLongitude` | `bool` | `true` | Spawn at `LatitudeDegrees` / `LongitudeDegrees` |
| `LatitudeDegrees` | `float` | `18` | Spawn latitude when using lat/lon |
| `LongitudeDegrees` | `float` | `12` | Spawn longitude when using lat/lon |
| `SpawnDirection` | `Vector3` | `(0,1,0)` | Unit direction from planet center when lat/lon is off |
| `ExtraHeight` | `float` | `0.25` | Lift above the sampled surface |
| `CapsuleHeight` / `CapsuleRadius` | `float` | `2` / `0.4` | Player capsule dimensions |
| `FirstPerson` | `bool` | `true` | Passed to `RigidbodyPlayer` |
| `AttachPlanetTool` | `bool` | `true` | Adds `PlanetTool` (dig/build along camera ray in play) |
| `AttachPostProcess` | `bool` | `true` | Adds a global `PostProcessVolume` on the player camera (lighter bloom, ACES grading, SSAO off by default, vignette, FXAA) |

**Behavior:**
- Resolves the nearest/active `PlanetTerrain` and stands the player on `SampleCollisionRadius` (same radius the motor snaps to). Isosurface / density rays can hit a pit or cave mouth and are not used for spawn
- `EnsurePostProcessVolume` attaches to the player camera child (or player root), unless the camera already has a `PostProcessVolume`: authored settings are kept. Fog is left off so `PlanetWeatherController` can drive it when present
- `EnsureSunLight` **enables** an existing directional light and turns on `CastShadows`; it only creates a new Sun if the scene has none
- Retries spawn for up to **12 seconds** while waiting for renderable leaves (`ActiveChunkCount > 0`); after timeout falls back without the leaf requirement
- Adds `Rigidbody`, `CapsuleCollider`, and `RigidbodyPlayer` if missing

Attach to the planet root or any scene object. See [Planet System](13_Planet_System.md).

---

## PlanetTool

Play-mode planet sculpting behavior (Standard Assets). Added automatically by `PlanetPlayerSpawner` when `AttachPlanetTool` is true.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `BrushRadius` | `float` | `0.6` | Brush radius in world units (play clamp **0.2–2.5**) |
| `BrushStrength` | `float` | `0.5` | Dig/build strength |
| `BrushFalloff` | `float` | `0.65` | Edge softness |
| `MaxApplyRatePerSecond` | `float` | `6` | Stroke rate limit |
| `MaxRayDistance` | `float` | `20000` | Max pick distance (clamped near large planets) |

**Input (Game View):**
- **LMB** / **Fire1** / **F** — dig
- **RMB** / **Shift+LMB** / **G** — build
- **`[` / `]`** — radius; **`-` / `=`** — strength

**Picking:** Game View uses the camera **screen ray** → `PlanetTerrain.RaycastDigTarget`, then `DigSphere(..., dir, hit.Normal)`. Scene View play clicks use `PlanetTool.ApplyStrokeAt` at the cursor hit (heightfield-oriented pick).

**Persistence:** stroke end calls `SaveVoxelEdits()`; clears player stand cache via `RigidbodyPlayer.InvalidateCollisionCache()`.

See [Planet System — Surface sculpting](13_Planet_System.md#surface-sculpting-editor--play).

---

## Networking components

The **Add Component → Networking** submenu lists behaviors in `Core/Component/Networking/`:

| Component | Purpose |
|-----------|---------|
| **NetworkIdentity** | Registers a GameObject with the network registry; **required** for any replicated object. |
| **NetworkTransform** | Optional — syncs transform (depends on `NetworkIdentity`). |
| **NetworkAnimator** | Optional — syncs `Animator` state (depends on `NetworkIdentity` + `Animator`). |
| **NetworkSyncVars** | Optional — reliable key/value sync (`int` / `float` / `bool` / `string`; depends on `NetworkIdentity`). |

### Core networking API (not Inspector components)

**`NetworkManager`** and **`NetworkTransport`** live under `Core/Networking/`. They are **not** `Behavior` components — you do **not** add them to a GameObject. There is no separate “network manager” script in the component folder comparable to a Unity `NetworkManager` **component**; hosting is done by calling the **static** API from your own `Behavior` or from the Standard Assets server UI.

| Type | Namespace / path | Role |
|------|------------------|------|
| `NetworkManager` | `Game_Engine.Core.Networking` | `StartServer` / `StartClient`, `Stop`, `Update`; RPCs; session ready / reconnect grace; sync vars; `BroadcastState` (optional **`ShouldReplicateToPeer`**, **`OmitUnchangedStateInBroadcast`**); **`NetworkInterest`** distance/layer/visibility helpers; **`ServerTransferOwnership`**; registry; spawn/despawn; client input; rate limits; **`BroadcastReliableStateSnapshotFor`**; **`NetworkWorldDiagnostics`** (see [09 — Scene & Project](09_Scene_And_Project_Management.md#networking)) |
| `NetworkTransport` | `Game_Engine.Core.Networking` | UDP transport (reliable + unreliable); ping keepalive, idle timeouts; **`SimulatedIncomingPacketLossChance`** (dev testing); used internally by `NetworkManager` |
| `NetworkGameplayRules` | `Game_Engine.Core.Networking` | Static: `IsAuthoritativePeer`, `IsRemoteProxy`, `IsLocallyControlledPlayer` — use in gameplay code with `NetworkIdentity` |
| `NetworkWorldDiagnostics` | `Game_Engine.Core.Networking` | `LogSharedWorldSnapshot()` — logs terrain/planet asset paths and seeds (called automatically once per scene while networking is active; see [09 — Scene & Project](09_Scene_And_Project_Management.md#networking)) |
| `NetworkJoinFlow` | `Game_Engine.Core.Networking` | `Host` / `Join` / `Leave` — connect, load play scene, send ready, optional reconnect claim |
| `LanDiscovery` | `Game_Engine.Core.Networking` | LAN UDP advertise / browse (default port 17777) |
| `NetworkLagCompensation` | `Game_Engine.Core.Networking` | Server pose history for rewind hit checks |
| `NetworkSecurity` | `Game_Engine.Core.Networking` | Shared-secret CONNECT auth + optional AES-GCM DATA encryption |
| `NetworkRelayServer` / `NetworkNat` | `Game_Engine.Core.Networking` | Built-in UDP relay (host+1) + `PlatformRelayConnect` hook |
| `NetworkHostMigration` | `Game_Engine.Core.Networking` | Listen-server roster + promote/reconnect on host loss |
| `NetworkChat` / `NetworkVoice` | `Game_Engine.Core.Networking` | Text chat; voice stub only |
| `NetworkServerAdmin` | `Game_Engine.Core.Networking` | Max players, kick, IP ban (`NetworkManager.KickPeer` / `BanPeer` / `MaxPlayers`) |
| `DedicatedServerHost` | `Game_Engine.Core.Networking` | Headless host (`Engine.Player --dedicated`); stdin: status/kick/ban/say/quit |

### Server host UI (Standard Assets)

| Asset | Path |
|-------|------|
| **ServerHostController** | `Standard Assets/Code Examples/UI/ServerHostController.cs` — Canvas UI: Start/Stop server, optional game scene name and save slot (`SceneManager` / `SaveManager`), **`MaxPlayers`**, rolling log lines via `Log.Logged`. |
| **Server.scene** | `Standard Assets/UI/Server.scene` — example layout using that controller. |
| **MainMenuController** | `Standard Assets/Code Examples/UI/MainMenuController.cs` — Play, **Join** via **`NetworkJoinFlow`**, Settings, Quit. Optional **`PreferLanDiscovery`** + lobby list (`Lobby List` / prev/next), **`JoinSharedSecret`**, **`ReconnectToken`**, **`SendReadyAfterJoin`**. |
| **Main Menu.scene** | `Standard Assets/UI/Main Menu.scene` — template menu scene (includes Join). Copy into your project’s `Scenes/` or open from Standard Assets after install. |
| **DedicatedServerBootstrap** | `Standard Assets/Code Examples/Networking/DedicatedServerBootstrap.cs` — auto-host without Server Host UI. Prefab: `Prefabs/Networking/DedicatedServer.prefab`. |
| **NetworkPlayerSpawner** | `Standard Assets/Code Examples/Networking/NetworkPlayerSpawner.cs` — spawn owned player prefabs on connect/ready. Prefab: `Prefabs/Networking/NetworkPlayerSpawner.prefab` (uses `NetworkPlayer.prefab`). |
| **NetworkChatHud** | `Standard Assets/Code Examples/Networking/NetworkChatHud.cs` — chat log + input → **`NetworkChat`**. Prefab: `Prefabs/Networking/NetworkChatHud.prefab`. |
| **NetworkedHealth** | `Standard Assets/Code Examples/Networking/NetworkedHealth.cs` — server HP via **`NetworkSyncVars`** (on `NetworkPlayer.prefab`). |

A listen-only server with no replicated entities needs only `NetworkManager` and optionally `ServerHostController`. Put **NetworkIdentity** (and **NetworkTransform** / **NetworkAnimator** when needed) on GameObjects that must replicate to clients.

---

## NetworkIdentity

Network identity component that identifies a GameObject for multiplayer synchronization. Must be attached to any networked object.

| Property       | Type    | Default | Description                          |
|----------------|---------|---------|--------------------------------------|
| `NetworkId`    | `uint`  | `0`     | Unique ID for replication. **Prefer a stable non-zero value** saved in the scene so server and clients map the same object. If `0` while networking is active, `NetworkManager` may auto-assign (with a warning — registration order can differ between peers). Duplicate IDs on two objects are rejected at registration. |
| `IsLocalPlayer`| `bool`  | `false` | True if owned by the local player    |
| `OwnerPeerId`  | `int`   | `-1`    | Peer ID of the owner (-1 = server). Set by **`ServerSpawn(..., ownerPeerId)`** for runtime objects; used with **`DespawnOwnedRuntimeSpawnsOnDisconnect`** / reconnect grace. |
| `InterestRadius` | `float` | `0`  | When &gt; 0 with **`NetworkInterest.EnableDistanceFilter`**, overrides the default interest radius. |
| `AlwaysReplicate` | `bool` | `false` | Always included in interest filters / never hidden by client visibility. |

**Static:** `StatePayloadFormatVersion` — `3` = delta (default), `2` = quantized, `1` = float state (see [09 — Security & limits](09_Scene_And_Project_Management.md#security-limits-and-trust)).

**Read-only:**
- `HasAuthority` — true if the local machine controls this object (server or owner). For gameplay branching, see also **`NetworkGameplayRules`** (`IsAuthoritativePeer`, `IsRemoteProxy`, `IsLocallyControlledPlayer`).

**Methods:**
- `SerializeState()` — serialize transform and component state to bytes
- `DeserializeState(data)` — apply network state (with interpolation via NetworkTransform)

---

## NetworkSyncVars

Reliable key/value bag for gameplay fields that are not part of the transform state stream. Requires **`NetworkIdentity`**.

| API | Description |
|-----|-------------|
| `SetInt` / `SetFloat` / `SetBool` / `SetString` | Mark dirty and queue from the authoritative peer (server, or owning client via server relay) |
| `TryGetInt` / `TryGetFloat` / `TryGetBool` / `TryGetString` | Read local cached values |
| Caps | Max **64** keys; strings capped at **256** chars |

Late-joining clients receive a full snapshot after connect. See [09 — Networking](09_Scene_And_Project_Management.md#networking).

---

## NetworkTransform

Synchronizes position, rotation, and scale over the network with smooth interpolation.

| Property              | Type    | Default | Description                          |
|-----------------------|---------|---------|--------------------------------------|
| `InterpolationSpeed`  | `float` | `15`    | Interpolation speed (higher = snappier) |
| `PositionThreshold`   | `float` | `0.01`  | Minimum position change to sync      |
| `RotationThreshold`   | `float` | `0.5`   | Minimum rotation change to sync (degrees) |
| `SyncRate`            | `float` | `20`    | Updates per second                   |
| `SyncPosition`        | `bool`  | `true`  | Enable position syncing              |
| `SyncRotation`        | `bool`  | `true`  | Enable rotation syncing              |
| `SyncScale`           | `bool`  | `false` | Enable scale syncing                 |

The server broadcast path calls `NetworkIdentity.ShouldBroadcastState()`, which asks `NetworkTransform.ConsumeShouldSend()`. Updates go out only when **SyncRate** elapsed and position/rotation moved past the thresholds (first tick is forced). Non-authority peers interpolate toward the last received pose.

**Requires:** NetworkIdentity (auto-added via `[Require]`)

---

## NetworkAnimator

Synchronizes animation state machine parameters and state transitions over the network.

| Property    | Type    | Default | Description                          |
|-------------|---------|---------|--------------------------------------|
| `SyncRate`  | `float` | `10`    | Animation sync rate (updates/sec)    |

Automatically detects changes in animation state names, float parameters, and bool parameters, then broadcasts updates to remote peers via RPC.

**Requires:** NetworkIdentity, Animator (auto-added via `[Require]`)

---

## ReverbZone

Audio reverb zone that applies reverb effects to audio sources when the AudioListener enters its volume.

| Property           | Type           | Default | Description                          |
|--------------------|----------------|---------|--------------------------------------|
| `Preset`           | `ReverbPreset` | `Room`  | Reverb preset (10 presets available) |
| `MinDistance`       | `float`        | `5`     | Inner radius (full reverb)           |
| `MaxDistance`       | `float`        | `20`    | Outer radius (reverb fades to zero)  |
| `DecayTime`        | `float`        | `1.5`   | Reverb decay time (custom preset)    |
| `Density`          | `float`        | `1`     | Echo density (custom preset)         |
| `Diffusion`        | `float`        | `1`     | Diffusion level (custom preset)      |

**Available presets:** `None`, `Room`, `Hall`, `Cathedral`, `Cave`, `Arena`, `Forest`, `Underwater`, `Bathroom`, `StoneRoom`, `Auditorium`

**Features:**
- **Distance-based blending** — reverb fades smoothly between inner and outer radius
- **Overlapping zones** — closest zone takes priority
- **Custom parameters** — when Preset is `None`, manual reverb parameters are used
- **Playback** — Windows playback mixes a short feedback delay. Wet amount is the zone weight times the preset decay. No zone, or a listener outside every zone, stays dry. Stereo pan (`-1` left, `+1` right) is applied on the same path.

---

## Custom Script Components

Any C# class inheriting from `Behavior` in the project's `Assets/` or `Packages/` folders becomes a component that can be added to GameObjects via the "Add Component" dropdown in the Inspector.

### Example
```csharp
using Game_Engine.Core;
using System.Numerics;

public class Spinner : Behavior
{
    [Persist] public float Speed { get; set; } = 90f;
    [Persist] public string Label { get; set; } = "Hello";
    [Persist] public bool Active { get; set; } = true;

    public override void Update()
    {
        if (!Active) return;

        var rot = gameObject.Transform.Rotation;
        rot.Y += Speed * Time.DeltaTime;
        gameObject.Transform.Rotation = rot;
    }
}
```

### Supported Persist Types
`string`, `int`, `float`, `bool`, `Vector3`, `Color`, enums, `List<T>`, `float[]`

### Available APIs in Scripts
```csharp
// Current game object
gameObject.Name
gameObject.Transform.Position / Rotation / Scale
gameObject.Children
gameObject.Parent

// Components
var cam = GetComponent<Camera>();
var renderer = GetOrAddComponent<MeshRenderer>();
bool hasMesh = HasComponent<MeshFilter>();

// Input (play mode only) — use axes/actions so gamepad remapping applies
float h = Input.GetAxis("Horizontal");
float v = Input.GetAxis("Vertical");
bool jumped = Input.GetActionDown("Jump");
bool used = Input.GetActionDown("Interact");
Vector2 mouse = Input.MouseDelta;
bool p2Jump = Input.GetActionDown("Jump", 1);   // player 2's pad only
for (int i = 0; i < Input.TouchCount; i++) { var t = Input.GetTouch(i); /* t.Position, t.Phase */ }
Input.DisableActionMap("Gameplay");             // e.g. while a menu is open

// Time
float dt = Time.DeltaTime;
float elapsed = Time.ElapsedTime;

// Logging
LogInfo("Something happened");
LogWarning("Watch out");
LogError("Something broke");
LogSuccess("Completed!");
LogDebug("Debug info");

// Scene
SceneService.Root   // top-level GameObjects
SceneService.Add(newGameObject);
SceneService.Remove(gameObject);

// Runtime scene loading
SceneManager.LoadScene("Main Menu");

// Scene queries
var cam = SceneQuery.FindBehaviors<Camera>().FirstOrDefault();
var player = SceneQuery.FindByName("Player");
var weapon = SceneQuery.FindByPath("Player/RightHand/Weapon");
```

---

## Runtime UI System

The engine includes a full GPU-rendered runtime UI system for in-game interfaces (HUDs, menus, dialogs). UI elements are components attached to GameObjects, laid out with an anchor-based `RectTransform`, and rendered in batches by the `CanvasRenderer`.

### Architecture

```
Canvas (root)
  └─ RectTransform (layout)
       └─ UIElement subclasses (visuals + interaction)
            ├─ UIText        — Bitmap font text
            ├─ UIImage       — Sprite / texture
            ├─ UIButton      — Clickable button
            ├─ UIPanel       — Background panel
            ├─ UISlider      — Value slider
            ├─ UIToggle      — Checkbox toggle
            ├─ UIInputField  — Text input box
            ├─ UIProgressBar — Non-interactive progress fill
            ├─ UILayoutGroup       — Vertical / horizontal child stack
            ├─ UIGridLayoutGroup   — Equal cells in rows / columns
            ├─ UIContentSizeFitter — Resize to content (layout, text or children)
            ├─ UIScrollView        — Clip + wheel / drag / touch scroll with inertia
            └─ UIDropdown          — Cycle options (click, arrows, submit)
```

The `UIEventSystem` processes pointer, keyboard, and gamepad input each frame, raycasting against `RectTransform` rects on **Screen Space Overlay** and **Screen Space Camera** canvases (both currently draw as overlays), topmost `SortOrder` first. When no screen-space element is hit, the pointer is turned into a ray from the active camera and tested against **World Space** canvases; the nearest canvas with an element under the ray wins (3D geometry in front of a world canvas does not block the click). It keeps `UIElement.IsPointerOver` and `UIElement.IsPointerPressed` in sync. `UIEventSystem.PointerOverUI` can be checked to prevent game input when the pointer is over a UI element. Touch input drives the UI through mouse emulation (first finger = left button).

**Focus navigation.** `UIEventSystem.FocusedElement` is the keyboard/pad selection; set it from code with `UIEventSystem.Focus(element)`. **Tab** / **Shift+Tab** step through `Focusable` elements in hierarchy order. Arrow keys and the D-pad move **spatially** (`UIEventSystem.NavigationMode = UINavigationMode.Spatial`, the default): the nearest focusable element in that direction wins, favouring elements straight ahead (`SpatialPerpendicularWeight`, default 2). An element's `NavigateUp/Down/Left/Right` (GameObject names, set in the Inspector) override the spatial choice. If nothing lies in that direction focus falls back to the next/previous element (`SpatialFallbackToSequential`). `UINavigationMode.Sequential` restores the old list order for every arrow. Left/Right on a focused `UISlider` change its value and on a `UIDropdown` cycle its options. **Enter**, **Space**, or gamepad **A** submit. Navigation pauses while `InputRebinder` is listening.

**Dragging.** `OnDrag(delta)` receives the pointer movement in viewport pixels (Y down) each frame after the pointer moved more than 3 px; `OnEndDrag()` runs on release. Elements that do not override `OnDrag` (buttons, images, panels…) pass the drag to the nearest enclosing `UIScrollView`, so lists scroll when dragged anywhere, including by touch.

**Renderer helpers.** `Canvas.GetScreenSpaceCanvases()` and `Canvas.GetWorldSpaceCanvases()` return active canvases sorted by `SortOrder` without allocating (the list is reused, iterate it immediately). `canvas.GetWorldSpaceModelMatrix()` is the canvas-pixels → world matrix and `canvas.TryRaycastWorld(origin, dir, out point, out distance)` hits a world canvas with a ray.

Before each element is drawn, `CanvasRenderer` calls `AdvanceOpacityTransition` so optional opacity easing (`OpacityTargetEnabled`, `OpacityTarget`, `OpacityTransitionSpeed`) runs every frame.

---

### Canvas

Root component for runtime UI rendering. Attach to a GameObject to enable UI rendering for that hierarchy. All UI children must have a `RectTransform`.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `RenderMode` | `CanvasRenderMode` | `ScreenSpaceOverlay` | How the canvas is rendered |
| `SortOrder` | `int` | `0` | Drawing priority (higher = on top) |
| `PixelPerfect` | `bool` | `true` | Snap to pixel grid for crisp edges |
| `ScaleMode` | `CanvasScaleMode` | `ScaleWithScreenSize` | How the canvas scales with screen size |
| `ReferenceResolutionX` | `float` | `1920` | Design width for ScaleWithScreenSize |
| `ReferenceResolutionY` | `float` | `1080` | Design height for ScaleWithScreenSize |
| `MatchWidthOrHeight` | `float` | `0.5` | 0 = match width, 1 = match height |
| `WorldSizeX` | `float` | `5` | Width in world units (WorldSpace mode) |
| `WorldSizeY` | `float` | `3` | Height in world units (WorldSpace mode) |

**Render Modes:**
| Mode | Description |
|------|-------------|
| `ScreenSpaceOverlay` | Drawn after post-processing, always on top. Coordinates in pixels. |
| `ScreenSpaceCamera` | Uses the same screen-space overlay draw and hit-test path as Overlay (post-process compositing is shared for now). |
| `WorldSpace` | Lives in 3D world space on a GameObject. |

**Scale Modes:**
| Mode | Description |
|------|-------------|
| `ConstantPixelSize` | UI elements retain their pixel size regardless of screen size |
| `ScaleWithScreenSize` | UI scales with screen size based on reference resolution |
| `ConstantPhysicalSize` | UI elements retain their physical size (DPI-aware) |

---

### RectTransform

Defines a 2D rectangle for UI layout using anchor-based positioning relative to a parent `RectTransform` (or the Canvas root). Lives alongside `Transform` on the same GameObject.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `AnchorMinX/Y` | `float` | `0.5` | Bottom-left anchor (0–1 relative to parent) |
| `AnchorMaxX/Y` | `float` | `0.5` | Top-right anchor (0–1 relative to parent) |
| `PivotX/Y` | `float` | `0.5` | Local origin point (0–1) |
| `AnchoredPositionX/Y` | `float` | `0` | Offset from anchor centre (pixels) |
| `SizeDeltaX` | `float` | `160` | Width when anchors are together / delta when apart |
| `SizeDeltaY` | `float` | `40` | Height when anchors are together / delta when apart |
| `Rotation2D` | `float` | `0` | 2D rotation in degrees |
| `ScaleX/Y` | `float` | `1` | 2D scale multiplier |

**Key Methods:**
- `GetRect(parentRect)` — compute screen-space rect from parent rect
- `GetWorldRect(canvasRect)` — walk hierarchy to compute final screen rect
- `GetWorldCorners(canvasRect, corners)` — get 4 corners (supports 2D rotation)
- `ContainsScreenPoint(point, canvasRect)` — point-in-rect hit test

---

### UIElement (Base Class)

Abstract base class for all UI elements. Requires `RectTransform`. Provides common visual properties and pointer-event callbacks.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Raycastable` | `bool` | `true` | Whether this element receives pointer events |
| `Color` | `Color` | `White` | Base tint color |
| `Opacity` | `float` | `1` | Opacity (0 = transparent, 1 = opaque) |
| `Focusable` | `bool` | `false` | Hint for focus-capable controls (input fields set this in their constructor) |
| `OpacityTransitionSpeed` | `float` | `0` | Seconds to ease `Opacity` toward `OpacityTarget` when targeting is enabled (`0` = no easing from this path) |
| `OpacityTargetEnabled` | `bool` | `false` | When true, opacity eases toward `OpacityTarget` each frame |
| `OpacityTarget` | `float` | `1` | Target opacity (0–1) when `OpacityTargetEnabled` is true |
| `NavigateUp/Down/Left/Right` | `string` | `""` | Name of the GameObject to focus for that arrow / D-pad direction (empty = spatial) |

**Runtime (not serialized):**

| Member | Description |
|--------|-------------|
| `IsPointerOver` | True while the pointer is over this element |
| `IsPointerPressed` | True while the primary button is held after a press began on this element |

**Pointer Events (virtual):**
| Method | When Called |
|--------|------------|
| `OnPointerEnter()` | Pointer enters this element's rect |
| `OnPointerExit()` | Pointer leaves this element's rect |
| `OnPointerDown()` | Pointer button pressed over this element |
| `OnPointerUp()` | Pointer button released over this element |
| `OnPointerClick()` | Click (press + release) on this element |
| `OnDrag(delta)` | Each frame while dragging (delta in viewport pixels, Y down) |
| `OnEndDrag()` | When a drag ends |

---

### UIText

Renders text using a bitmap font atlas (BMFont `.fnt` format). Supports font size scaling, alignment, word wrap, and SDF text rendering. If no font path is set, a default font atlas is auto-generated.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Text` | `string` | `"Text"` | The text string to display |
| `FontSize` | `float` | `24` | Font size in canvas pixels |
| `FontPath` | `string` | `""` | Path to BMFont `.fnt` file (empty = auto-generated default) |
| `Alignment` | `TextAnchor` | `Left` | Horizontal alignment (`Left`, `Center`, `Right`) |
| `WordWrap` | `bool` | `true` | Wrap text to fit the rect width |
| `LineSpacing` | `float` | `1.0` | Line spacing multiplier |
| `RichText` | `bool` | `true` | Parse inline style tags |

**Rich text:** `<b>`, `<i>`, `<color=#RGB|#RGBA|#RRGGBB|#RRGGBBAA|name>`, `<size=32>` / `<size=32px>` / `<size=150%>`. Tags nest; unknown or malformed tags are drawn as typed; an unclosed tag runs to the end of the text. Mixed sizes share a baseline; tabs count as 4 spaces.

**Character set:** the auto-generated default font covers ASCII, Latin-1 Supplement, Latin Extended-A and common punctuation (… “ ” ‘ ’ – — € • ™). Any other character is added to the font atlas automatically the first time it is drawn (it shows `?` for one frame; the atlas grows up to 2048×8192). Pre-load characters with `DefaultFontGenerator.AddCharacters("ΩЖ…")`. Older ASCII-only generated fonts are upgraded in place; hand-made BMFont files are never modified. Xbox builds use the baked set only.

**Measuring:** `uiText.GetPreferredSize(maxWidth)` or `UIText.MeasureText(font, text, size, richText, maxWidth)`.

---

### UIImage

Renders a sprite or texture inside a `RectTransform`. Supports simple stretch, 9-slice, tiled, and filled image modes.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `SpritePath` | `string` | `""` | Path to image file |
| `ImageType` | `ImageType` | `Simple` | Rendering mode |
| `FillAmount` | `float` | `1` | Fill (0–1) for `Filled` mode |
| `PreserveAspect` | `bool` | `false` | Maintain original aspect ratio |
| `SpriteRotation` | `int` | `0` | Clockwise rotation in degrees (snapped to 0°, 90°, 180°, 270°) |

**Image Types:**
| Type | Description |
|------|-------------|
| `Simple` | Stretch to fill the rect |
| `Sliced` | 9-slice rendering for resizable UI panels |
| `Tiled` | Tile the image to fill the rect |
| `Filled` | Horizontal fill controlled by `FillAmount` |

---

### UIButton

Interactive button that responds to pointer events. Drives a sibling `UIImage` color based on hover/press/disabled state with smooth color transitions. Visual state follows `IsPointerOver` / `IsPointerPressed` each frame so the pressed style stays correct if the pointer leaves the button while held.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Interactable` | `bool` | `true` | Whether the button can be clicked |
| `NormalColor` | `Color` | `#FFFFFF` | Color in normal state |
| `HighlightedColor` | `Color` | `#E0E0E0` | Color when hovered |
| `PressedColor` | `Color` | `#B0B0B0` | Color when pressed |
| `DisabledColor` | `Color` | `#808080` | Color when not interactable |
| `FadeDuration` | `float` | `0.1` | Color transition speed (0 = instant) |

**Events:**
- `OnClick` — `Action` fired when the button is clicked
- `OnClickEvent` — Inspector-wired `EngineEvent` (see [06 — Inspector-wired events](06_Scripting_And_Extensibility.md#inspector-wired-events-engineevent)). `UIToggle`, `UISlider`, `UIDropdown`, `UIInputField` and `TriggerVolume` have matching `...Event` lists.

**Usage:**
```csharp
var btn = GetComponent<UIButton>();
btn.OnClick += () => LogInfo("Button clicked!");
```

---

### UIPanel

A simple colored or textured rectangular background. Useful as a container/backdrop for other UI elements.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `SpritePath` | `string` | `""` | Optional background image |

Inherits `Color` and `Opacity` from `UIElement`.

---

### UISlider

A draggable slider for selecting a value within a range. Renders a background track, fill bar, and handle knob.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `MinValue` | `float` | `0` | Minimum slider value |
| `MaxValue` | `float` | `1` | Maximum slider value |
| `Value` | `float` | `0` | Current value |
| `WholeNumbers` | `bool` | `false` | Restrict to integers |
| `Interactable` | `bool` | `true` | When false, pointer drags/clicks do not change the value |
| `StepSize` | `float` | `0` | If greater than zero, snaps the value to multiples of this step after pointer input (`WholeNumbers` still rounds to integers) |
| `Direction` | `SliderDirection` | `LeftToRight` | Slider direction |
| `BackgroundColor` | `Color` | `#404040` | Track background color |
| `FillColor` | `Color` | `#40A0FF` | Fill bar color |
| `HandleColor` | `Color` | `White` | Handle knob color |
| `HandleSize` | `float` | `0.8` | Handle size as fraction of thickness (clamped roughly 0.05–1) |

**Directions:** `LeftToRight`, `RightToLeft`, `BottomToTop`, `TopToBottom`

**Events:**
- `OnValueChanged` — `Action<float>` fired when the value changes

**Usage:**
```csharp
var slider = GetComponent<UISlider>();
slider.OnValueChanged += (val) => LogInfo($"Volume: {val:F2}");
```

---

### UIToggle

A checkbox/toggle switch that alternates between on and off states. Renders a background box with a checkmark indicator when active.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `IsOn` | `bool` | `false` | Current toggle state |
| `Interactable` | `bool` | `true` | Whether the toggle can be interacted with |
| `BackgroundColor` | `Color` | `#505050` | Background when off |
| `ActiveColor` | `Color` | `#40A0FF` | Background when on |
| `CheckmarkColor` | `Color` | `White` | Checkmark indicator color |
| `CheckmarkInset` | `float` | `0.15` | Checkmark inset (0–0.5) |
| `HoverBackgroundColor` | `Color` | transparent | When alpha &gt; 0 and the toggle is interactable, blended onto the background while hovered |

**Events:**
- `OnValueChanged` — `Action<bool>` fired when the toggle state changes

---

### UIInputField

A text input box with cursor, selection, placeholder text, and keyboard input handling. Captures keyboard input when focused (clicked).

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Text` | `string` | `""` | Current text content |
| `Placeholder` | `string` | `"Enter text..."` | Placeholder when empty |
| `CharacterLimit` | `int` | `0` | Max characters (0 = unlimited) |
| `ContentType` | `InputFieldContentType` | `Standard` | Input validation mode |
| `FontSize` | `float` | `20` | Font size in canvas pixels |
| `FontPath` | `string` | `""` | Path to BMFont `.fnt` file |
| `ReadOnly` | `bool` | `false` | Prevent editing |
| `BackgroundColor` | `Color` | `#303030` | Background color |
| `TextColor` | `Color` | `White` | Text color |
| `PlaceholderColor` | `Color` | `#808080` | Placeholder text color |
| `CursorColor` | `Color` | `White` | Cursor color |
| `SelectionColor` | `Color` | `#6040A0FF` | Selection highlight color |
| `FocusedBorderColor` | `Color` | `#FF40A0FF` | Focus outline color (alpha 0 disables the outline) |
| `FocusBorderWidth` | `float` | `2` | Outline thickness in canvas pixels (clamped when drawing) |
| `DeselectOnClickOutside` | `bool` | `true` | When true, a primary click that does not hit this field clears focus |

**Content Types:** `Standard`, `IntegerNumber`, `DecimalNumber`, `Alphanumeric`, `Password`

**Events:**
- `OnValueChanged` — `Action<string>` fired when the text changes
- `OnEndEdit` — `Action<string>` fired when the user presses Enter

- `OnValueChangedEvent` / `OnEndEditEvent` — Inspector-wired `EngineEvent<string>` lists (value-changed fires only after Start)

**Keyboard Support:** Arrow keys, Home, End, Backspace, Delete, Escape (unfocus), Enter (submit)

**Selection & clipboard:** Shift+Arrows, Shift+Home/End, Ctrl+Arrows (word jump), Ctrl+A, mouse drag, double-click (word), Shift+click (extend). Ctrl+Backspace/Ctrl+Delete delete a word. Ctrl+C / Ctrl+X / Ctrl+V (also Ctrl+Insert, Shift+Insert, Shift+Delete). Password fields display `•` and block copy/cut. Pasted text is filtered by `ContentType` and `CharacterLimit`. The text scrolls horizontally to keep the caret visible. Typed symbols follow a US layout (no IME/AltGr); mouse placement works on screen-space canvases.

**Scripting:** `CaretPosition`, `Select(a, b)`, `SelectAll()`, `SelectedText`, `HasSelection`, `InsertText(s)`, `DeleteSelection()`, `Copy()`, `Cut()`, `Paste()`, `Blur()`. Custom hosts can redirect the clipboard with `ClipboardBridge.SetTextHandler` / `GetTextHandler` (headless/tests use an in-process buffer).

---

### LocalizedText

Drives the sibling `UIText` from a localization string table and refreshes when `Localization.CurrentLanguage` changes. See [06 — Localization](06_Scripting_And_Extensibility.md#localization).

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Key` | `string` | `""` | String-table key (e.g. `menu.play`) |
| `Fallback` | `string` | `""` | Text used when the key is missing in every language |

Text is only written when the key resolves or a fallback is set.

---

### UIProgressBar

Read-only progress indicator: draws a track and fill like `UISlider` but does not handle pointer input. Use for loading bars, cooldown strips, etc.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `MinValue` | `float` | `0` | Range start |
| `MaxValue` | `float` | `1` | Range end |
| `Value` | `float` | `0.5` | Current value (clamped between min and max) |
| `Direction` | `SliderDirection` | `LeftToRight` | Fill direction |
| `BackgroundColor` | `Color` | `#404040` | Track color |
| `FillColor` | `Color` | `#40A0FF` | Fill color |

**Members:** `NormalizedValue` — fill amount in 0–1 after clamping.

---

### UILayoutGroup

Stacks child `RectTransform`s in a column (`Axis = Vertical`) or row with `Padding` and `Spacing`. `ChildControlWidth` / `ChildControlHeight` stretch children across the cross axis; otherwise `ChildWidth` / `ChildHeight` size them. `GetPreferredSize(width, height)` returns the size the stack needs. Layout runs in `OnEnable` and every `LateUpdate`; call `ApplyLayout()` to force it.

---

### UIGridLayoutGroup

Places children in a grid of equal cells.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `CellWidth` / `CellHeight` | `float` | `100` | Cell size in canvas pixels (children are resized to it) |
| `SpacingX` / `SpacingY` | `float` | `8` | Gap between cells |
| `Padding` | `float` | `8` | Inset on every side |
| `Constraint` | `UIGridConstraint` | `Flexible` | `Flexible` fits as many columns as the rect is wide; `FixedColumnCount` / `FixedRowCount` use `ConstraintCount` |
| `ConstraintCount` | `int` | `2` | Columns or rows for the fixed constraints |
| `StartCorner` | `UIGridCorner` | `UpperLeft` | Corner the first cell sits in (`UpperRight`, `LowerLeft`, `LowerRight` mirror the grid) |
| `StartAxis` | `UILayoutAxis` | `Horizontal` | Fill a row first (`Horizontal`) or a column first (`Vertical`) |

`GetGridSize(count, width)` and `GetPreferredSize(width)` report the resulting columns × rows and pixel size; `ApplyLayout()` forces a layout pass.

---

### UIContentSizeFitter

Resizes its own `RectTransform` to fit its content each `LateUpdate`: the preferred size of a `UILayoutGroup` / `UIGridLayoutGroup` on the same object, else a `UIText`'s measured text, else the bounds of its child rects. `HorizontalFit` (default `Unconstrained`) and `VerticalFit` (default `PreferredSize`) choose which axes are fitted. Put it on a scroll view's `Content` to size the list yourself; the scroll view then reads the fitted size.

---

### UIScrollView

Clips its children to its rect and scrolls **one content container** with the mouse wheel (while the pointer is over the view or anything inside it), by dragging, or by touch.

**Content:** a child named `Content` if there is one, else the only child. When the view has several loose children, or a `UILayoutGroup` / `UIGridLayoutGroup` on itself (the old setup), a `Content` child is created when play starts, the children move into it and the layout group moves onto it (turn off `AutoCreateContent` to keep children loose; they then do not scroll). Assign `Content` from code to choose the container.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Horizontal` | `bool` | `false` | Scroll along X instead of Y |
| `ScrollSensitivity` | `float` | `32` | Canvas pixels per wheel notch |
| `AutoContentSize` | `bool` | `true` | Measure the content (layout preferred size, fitter result or child bounds) and size `Content` to it |
| `ContentSize` | `float` | `400` | Content length used when `AutoContentSize` is off |
| `AutoCreateContent` | `bool` | `true` | Wrap loose children in a `Content` object at runtime |
| `Inertia` | `bool` | `true` | Keep moving after a drag is released |
| `DecelerationRate` | `float` | `0.135` | Fraction of velocity kept per second while coasting |
| `Elastic` | `bool` | `true` | Allow dragging past the ends and spring back |
| `Elasticity` | `float` | `0.1` | Spring-back time in seconds |
| `ShowScrollbar` | `bool` | `true` | Draw a thin scrollbar thumb while the content overflows |
| `ScrollbarWidth` | `float` | `6` | Thumb thickness in canvas pixels |
| `ScrollbarColor` | `Color` | white, 60% alpha | Thumb color |

**Runtime:** `Offset` (canvas pixels, 0 = top/left), `MaxOffset`, `NormalizedPosition`, `SetOffset(px)`, `SetNormalizedPosition(0..1)`, `Velocity`, `EffectiveContentSize`, `ViewSize`. Dragging moves the content with the pointer (dragging down reveals earlier items).

```
ItemList (RectTransform 300×400, UIPanel, UIScrollView)
└── Content (RectTransform — top-stretch, UILayoutGroup)   ← created for you from loose children
    ├── Item 1 (RectTransform, UIButton)
    ├── Item 2 …
```

---

### Setting Up a UI Hierarchy

A typical in-game HUD setup:

```
HUD (Canvas — ScreenSpaceOverlay, SortOrder=0)
├── HealthBar (RectTransform, UIPanel — dark background)
│   └── HealthFill (RectTransform, UIImage — Filled, FillAmount bound to health)
├── ScoreText (RectTransform, UIText — "Score: 0", Alignment=Right)
├── PauseButton (RectTransform, UIImage + UIButton)
│   └── PauseIcon (RectTransform, UIImage — pause icon sprite)
└── SettingsPanel (RectTransform, UIPanel — hidden by default)
    ├── VolumeSlider (RectTransform, UISlider)
    ├── MuteToggle (RectTransform, UIToggle)
    └── PlayerName (RectTransform, UIInputField)
```

**Script example:**
```csharp
public class HealthBar : Behavior
{
    [Persist] public float MaxHealth { get; set; } = 100f;
    private float _currentHealth;
    private UIImage? _fillImage;

    public override void Start()
    {
        _currentHealth = MaxHealth;
        // Find the fill image on a child named "HealthFill"
        var fill = SceneQuery.FindByPath("HUD/HealthBar/HealthFill");
        _fillImage = fill?.Behaviors.OfType<UIImage>().FirstOrDefault();
    }

    public void TakeDamage(float amount)
    {
        _currentHealth = Math.Max(0, _currentHealth - amount);
        if (_fillImage != null)
            _fillImage.FillAmount = _currentHealth / MaxHealth;
    }
}
```

### HUD Hotbar (Standard Assets)

Shipped prefab **`Standard Assets/Prefabs/UI/Hotbar.prefab`** — a self-contained Screen Space Overlay canvas with a 9-slot bar at the bottom of the screen. Drag it from the Project panel onto the Hierarchy (or **Instantiate Prefab**). After **Include standard assets**, the path is `Assets/Standard Assets/Prefabs/UI/Hotbar.prefab`.

Controller: **`HotbarController`** (`Standard Assets/Code Examples/UI/HotbarController.cs`, compiled into the editor and linked into the player with the other UI samples).

```
Hotbar (Canvas SortOrder=10, HotbarController, RectTransform stretch)
└── Bar (UIPanel)
    └── Slot 1 … Slot 9 (UIImage + UIButton)
        ├── Selection (UIPanel highlight)
        ├── Icon (UIImage)
        ├── Cooldown (UIProgressBar, TopToBottom)
        ├── KeyHint (UIText)
        └── Count (UIText)
```

**Play mode:** keys **1–9** (and **0** if you add a 10th slot) select a slot; **LB / RB** (`HotbarPrevious` / `HotbarNext`) and **mouse wheel** cycle; clicking a slot does the same. The prefab ships with five colored placeholder icons so it reads as a hotbar before you hook inventory.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `SlotCount` | `int` | `9` | Visible slots (1–10). Extra prefab slots are hidden. |
| `UseNumberKeys` | `bool` | `true` | Digit / numpad select |
| `UseCycleInput` | `bool` | `true` | LB/RB actions + mouse wheel cycle |
| `PopulateDemoItems` | `bool` | `false` | If true, `Start` fills sample placeholder items |
| `SelectedIndex` | `int` | `0` | Zero-based selected slot |
| `SlotNormalColor` / `SlotSelectedColor` | `Color` | dark / blue-grey | Unselected / selected slot chrome |

### HUD Crosshair (Standard Assets)

Prefab **`Standard Assets/Prefabs/UI/Crosshair.prefab`** — Screen Space Overlay canvas with **`CrosshairController`**. Builds a hollow plus + optional center dot at screen center. On Xbox UWP, `HideFreePointerOnConsole` (default on) switches the host to gameplay aim mode (no free stick cursor) while the reticle is active.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Size` / `Thickness` / `Gap` | `float` | `28` / `3` / `6` | Arm length, bar thickness, hollow center gap |
| `DotSize` / `ShowDot` | `float` / `bool` | `3` / `true` | Center aim dot |
| `Visible` | `bool` | `true` | Show reticle |
| `HideFreePointerOnConsole` | `bool` | `true` | Hide Xbox free pointer while active |

**Script API:**
```csharp
var hotbar = SceneQuery.FindBehaviors<HotbarController>().FirstOrDefault();
if (hotbar == null) return;

hotbar.SetSlotIcon(0, "Assets/Icons/sword.png");
hotbar.SetSlotCount(2, 16);          // hidden when count ≤ 1
hotbar.SetSlotCooldown(0, 0.4f);     // 0 = none, 1 = full overlay
hotbar.SelectionChanged += index => LogInfo($"Equipped slot {index}");
```

---

## PlanetAtmosphere

`PlanetAtmosphere` is an Environment component that provides per-planet atmosphere and cloud rendering controls.

Attach it to the same `GameObject` as `PlanetTerrain` to drive:
- atmosphere blending (Rayleigh/Mie style controls, height and falloff)
- per-planet sun direction/intensity override or directional light usage
- planet ambient and sky tint used by terrain/water shading
- cloud shell controls (coverage, density, detail, speed, softness, lighting)

Key design rule:
- `PlanetAtmosphere` is independent from `Skybox`.
- Planet terrain/water/cloud rendering reads `PlanetAtmosphere` values, not `Skybox.Top`, `Skybox.Ambient`, or `Skybox.SunElevation`.
- When the **camera is inside** that planet’s atmosphere shell (`radius + AtmosphereHeight`), **Scene view and Game (play) view** also apply `PlanetAtmosphere.Ambient` to the **standard forward / deferred** lighting pass so meshes (imported biome trees, props, etc.) match planet terrain; shadows still use the scene directional light as before.

- `PlanetAtmosphere.RefreshPreviewState()` applies `TimeOfDay` sun direction and aurora child visibility immediately in Edit mode (used by the Solar System Creator for live sky/aurora previews outside Play mode).

### Day/Night Cycle

`PlanetAtmosphere` includes optional built-in day/night controls:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `EnableDayNightCycle` | `bool` | `false` | Enables automatic sun orbiting/time-of-day updates |
| `AutoAdvanceTime` | `bool` | `true` | Advances `TimeOfDay` each frame |
| `DayLengthMinutes` | `float` | `20` | Full cycle duration |
| `TimeOfDay` | `float` | `0.25` | Normalized cycle time (0..1) |
| `AxisX/Y/Z` | `float` | `(0,1,0)` | Orbit axis |
| `NoonDirectionX/Y/Z` | `float` | `(0.20,0.82,0.53)` | Sun direction at noon |
| `AutoAdjustSunIntensity` | `bool` | `true` | Blend `SunIntensity` through day/night |
| `DaySunIntensity` / `NightSunIntensity` | `float` | `1.0 / 0.5` | Day/night direct light levels |
| `AutoAdjustAmbient` | `bool` | `true` | Blend `Ambient` through day/night |
| `DayAmbient` / `NightAmbient` | `float` | `0.5 / 0.5` | Day/night ambient levels |
| `AutoAdjustSkyTint` | `bool` | `true` | Blend sky tint toward night colors as `TimeOfDay` approaches night |
| `NightZenithTintR/G/B` | `float` | `(0.05,0.10,0.25)` | Night zenith tint target used by planet atmosphere shading |
| `NightHorizonTintR/G/B` | `float` | `(0.03,0.06,0.16)` | Night horizon tint target used by planet atmosphere shading |
| `NightSkyHueShiftDegrees` | `float` | `-12` | Additional hue shift applied at night (degrees) |
| `NightSkyBrightness` | `float` | `0.42` | Night brightness multiplier for sky tint blending |

### Volumetric Cloud Shell

`PlanetAtmosphere` drives a physically lit volumetric spherical cloud shell (`PlanetClouds.vert.glsl` / `PlanetClouds.frag.glsl`) rendered via raymarching across `[PlanetRadius + CloudBaseHeight, PlanetRadius + CloudTopHeight]` from ground, inside-layer, and orbit views:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `EnableClouds` | `bool` | `true` | Enables the volumetric cloud shell pass |
| `CloudBaseHeight` | `float` | `120` | Inner cloud shell altitude above planet radius |
| `CloudTopHeight` | `float` | `220` | Outer cloud shell altitude above planet radius |
| `CloudCoverage` | `float` | `0.46` | Cloud coverage threshold (`0..1`) |
| `CloudDensity` | `float` | `1.0` | Volumetric extinction density multiplier |
| `CloudScale` | `float` | `3.5` | Macro spherical cloud pattern frequency |
| `CloudDetail` | `float` | `2.0` | Fine edge-erosion FBM detail frequency multiplier |
| `CloudSpeed` | `float` | `0.025` | Spherical longitude drift and billowing animation speed |
| `CloudSoftness` | `float` | `0.30` | Edge softness of cloud silhouettes |
| `CloudLightResponse` | `float` | `0.9` | Direct sunlight + self-shadowing response |
| `CloudSilverLining` | `float` | `0.65` | Henyey-Greenstein forward-scattering silver lining around the sun |
| `CloudColorR/G/B` | `float` | `(1.0, 0.99, 0.97)` | Sunlit cloud tint (blends into warm sunset/sunrise along terminator) |
| `CloudShadowColorR/G/B` | `float` | `(0.36, 0.44, 0.58)` | Shadowed underside and night-side ambient cloud tint |
| `CloudStepCount` | `int` | `16` | Raymarch steps (clamped to `<= 24` desktop; on Xbox / GLES, shader path allows up to **12** steps, **10** from inside the cloud layer at ground level) |

### Aurora and planetary rings

Graph **Aurora** / **PlanetaryRings** nodes push defaults onto these inspector fields at compile; you can tweak them per planet afterward.

| Property group | Key fields | Notes |
|----------------|------------|-------|
| **Aurora** | `EnableAurora`, `AuroraMinLatitude`, `AuroraIntensity`, `AuroraAltitude`, `AuroraSpeed`, `AuroraCurtainScale`, `AuroraColorA/B` RGB | Nightside polar curtains on a **second** atmosphere shell at `GroundRadius + AuroraAltitude` (additive; haze shell stays at `AtmosphereHeight`). A runtime Hierarchy child **`PlanetAurora`** (component `PlanetAurora`) is created under the atmosphere object so you can select and edit these fields; row is disabled (red) when `EnableAurora` is off. |
| **Rings** | `EnableRings`, `RingInnerRadiusMul`, `RingOuterRadiusMul`, `RingTiltDeg`, `RingRollDeg`, `RingBandFrequency`, `RingOpacity`, `RingColorR/G/B` | Rendered by `PlanetRings.vert/frag.glsl` after the atmosphere pass (alpha, planet shadow) |

---

## PlanetWeatherController

Biome-driven runtime weather controller for planets (`Clear`, `Cloudy`, `Rain`, `Snow`, `Storm`).

Primary responsibilities:

- biome-blended weather target selection and transition timing, including **seasonal winter** bias (`Winterness` from the graph `Season` node + an internal year clock)
- camera-anchored precipitation with **frustum spawn** (`SetCameraFrustumSpawn` from inverted `Camera.GetViewMatrix()` + `Input.ViewportSize` aspect) and visibility polling/culling (volumes within `PrecipitationHeight` of the camera are always visible — a FOV test treated “straight up” as off-screen and killed rain)
- precipitation renders in Game View / PlayerView **after post-processing** as a full-viewport particle overlay (avoids half-width viewport clipping from deferred SSAO/shadow passes)
- optional driving of atmosphere, post-process fog, and wind systems (land fog/lighting **off** while `UnderwaterQuery.AnyPlayerPlanetSubmerged`; rain/snow suppressed when submerged or camera underwater via `IsPrecipitationSheltered`)
- land fog tint from **`ComputeWeatherFogColor`** (local sun elevation on the planet); softened density and **`FogStart` ~22–44 m** to avoid bright night haze
- weather coupling output for vegetation and the terrain shader: `ApplyHeldWeatherIntensities` + `ApplyVegetationCoupling` + `PublishRuntimeWeather` run **every frame** (wetness/snow track live state between `StepWeather` ticks). Rain/storm holds wetness ≥ 0.9; snow holds coverage ≥ 0.85. `ApplyVegetationCoupling` pushes wetness/snow onto **every** entry in `PlanetVegetationSystem.ActiveSystems` so GPU grass and forest batches do not miss cover when multiple planet systems exist
- publishes `BiomeWeatherRuntime` (`Wetness`, `SnowCoverage`, `SnowIntensity`, `CloudTint`). Render passes use `BiomeWeatherRuntime.EffectiveSnowCover` (`max(SnowCoverage, active snowfall)`) for terrain `uSnowCoverage` and vegetation `uSnow`

Key toggles:

- `EnableWeather` — master switch (must be on in Play)
- `UpdateIntervalSeconds` — how often `StepWeather` re-picks targets (use **~0.3** for responsive snow; very large values make cover feel stuck)
- `ForceSnowWeather` — inspector override: locks `Snow`, keeps snowfall on, and builds cover without waiting for seasonal rolls (default **off**)
- `DriveAtmosphere` — cloud coverage/density/speed (damped slowly to avoid strobing)
- `DriveAtmosphereLighting` — default **off**. When `PlanetAtmosphere.EnableDayNightCycle` owns sun/ambient (`AutoAdjustSunIntensity` or `AutoAdjustAmbient`), leave this **off** or terrain/grass will flicker (weather steps fighting day/night every frame)
- `DrivePostProcessFog` — land fog density (also damped; uses grey tint, not volumetric fog)
- `DriveWind`

Read-only runtime (Inspector / scripts):

| Property | Meaning |
|----------|---------|
| `Winterness` | `0` summer peak → `1` winter peak from `SeasonPhase` + season clock |
| `SnowCoverage` | Accumulated ground/foliage cover `0..1` while snow is active |
| `SnowIntensity` | Live flake strength while in `Snow` state |

**SnowDrift vs this component:** biome graph **SnowDrift** nodes sculpt **baked crust height** (drifts above `snowLineAltitude`). `PlanetWeatherController` drives **runtime** flakes + shader cover on terrain, `PlanetGpuGrass`, `PlanetForestCanopy`, and vegetation `Standard.frag` — they are complementary; rebake the planet graph after changing SnowDrift landform params.

Precipitation performance controls:

| Property | Default | Purpose |
|----------|---------|---------|
| `EnablePrecipitationVisibilityPolling` | `true` | Poll camera/frustum proximity and skip precipitation work when volume is not visible |
| `PrecipitationVisibilityPollIntervalSeconds` | `0.2` | How often visibility is re-evaluated |
| `PrecipitationVisibilityMaxDistance` | `220` | Distance culling for precipitation volume from active camera |
| `PrecipitationVisibilityFovPaddingDegrees` | `20` | Extra angular margin to avoid hard pop at frustum edges |
| `PrecipitationHiddenClearDelaySeconds` | `0.8` | Delay before clearing hidden precipitation particles |
| `UsePrecipitationPerformanceBudget` | `true` | Enables CPU budget caps for weather precipitation |
| `MaxActivePrecipitationLayers` | `1` | Maximum simultaneously simulated layers |
| `RainMaxParticlesPerLayer` | `1800` | Per-layer rain particle cap |
| `SnowMaxParticlesPerLayer` | `900` | Per-layer snow particle cap |
| `RainEmissionRatePerLayer` | `220` | Rain spawn rate cap |
| `SnowEmissionRatePerLayer` | `85` | Snow spawn rate cap |
| `RainLifetimeSeconds` | `4.5` | Rain particle lifetime cap |
| `SnowLifetimeSeconds` | `10` | Snow particle lifetime cap |
| `DisableSurfaceHitForWeatherPrecipitation` | `true` | Skips per-particle planet surface hit checks for weather particles |

Recommended low-lag baseline:

- Keep `UsePrecipitationPerformanceBudget` enabled
- Keep `MaxActivePrecipitationLayers` at `1`
- Keep `DisableSurfaceHitForWeatherPrecipitation` enabled
- Increase `PrecipitationVisibilityPollIntervalSeconds` to `0.25`-`0.4` on low-end CPUs

---

## PlanetVegetationSystem

Chunk-aware planet vegetation runtime system.

Primary responsibilities:

- spawn/despawn vegetation by visible planet leaves and biome weights
- consume vegetation profiles and weighted grass/tree item lists
- apply weather/ecosystem response (growth/decay, wind response)
- enforce runtime spawn/update budgets

Key runtime controls:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `AutoSpawn` | `bool` | `false` | Enables periodic streaming-style vegetation update |
| `UsePlanetAssetPlacements` | `bool` | `false` | Use trees/grass positions from the `.planet` file instead of full biome regen (also turned on automatically when `AutoUseSavedPlacementsWhenPresent` and the asset has placement entries) |
| `AutoUseSavedPlacementsWhenPresent` | `bool` | `true` | After load, if the `.planet` JSON contains placement entries, enable stored-placement mode even if `useStoredPlacements` was omitted in older saves |
| `AutoSpawnWhenUsingSavedPlacements` | `bool` | `true` | When saved placements are imported, set `AutoSpawn` so instances appear over subsequent updates (budgeted) |
| `FullBiomePopulate` | `bool` | `true` | Manual spawn mode switch: full-leaf biome pass vs streaming-style pass |
| `CullVegetationWhenLeafNotActive` | `bool` | `false` | When `true`, despawns groups whose quad-leaf key is outside the active set; keys change on every planet LOD split/merge, so leave `false` or vegetation will constantly reset |
| `RemoveVegetationWhenVitalityExhausted` | `bool` | `false` | When `true`, removes instances after ecosystem vitality hits zero; default off so weather/decay does not delete placed trees |
| `TreeSurfaceNormalBlend` | `float` | `0.26` | How much to blend from planet radial toward sampled slope normal for trunk “up” (0 = radial-only, most stable; steep cliffs scale this down automatically) |
| `TreeMaxTiltFromRadialDegrees` | `float` | `28` | After blending, max angle between trunk up and planet radial (prevents sideways trees when slope normal is almost tangent to the sphere) |
| `TreeRadialSurfaceBias` | `float` | `0.48` | Extra meters along radial when placing tree anchors so feet clear the rendered shell vs analytical `SampleSurfaceRadius` (plus a small scale-based bump) |
| `ImportedTreeMeshEulerCorrection` | `Vector3` | `(0,0,0)` | Degrees added after alignment for **imported** biome/asset trees only (e.g. `(180,0,0)` if the FBX trunk grows along `-Y`). Prefabs: bake into the prefab. |

Root sinking uses trunk-up **and** radial passes so tilted trees don’t “pick” the wrong vertex along radial alone. Tree spawn rotation calls **`TransformUtil.AlignLocalUp`** (same path as the planet player capsule) so local **+Y** follows blended trunk-up on slopes everywhere on the sphere—not world Y.

**Imported FBX orientation:** before spawn, non-grass models are reoriented so the tallest AABB axis is **+Y** (common Z-up Unity exports get Rx(-90°)). Grass is detected by **filename** (`grass`, `meadow`, `fern`, …), not folder path—pines in a `new trees and grass` pack must not be classified as grass. Cached import templates key off model path + `|hier_v25_filename`; templates load on a **background thread** in play so the main thread does not stall on FBX import. Restart the editor after engine updates so stale sideways bakes are dropped.

**Play performance:** procedural spawn caps ~**24** trees / **~32** grass batches, ~**220 m** activation; `RefreshVegetation` ~**4 ms**/frame budget in play; deferred spawn until imported template is ready.

**Streaming keys:** vegetation groups use a fixed **18×18 face/UV cell** (`face:iu:iv`), not quadtree leaf IDs, so LOD split/merge does not pop plants. Despawn radius uses ~**1.45×** spawn radius hysteresis. With `BatchGrassPerLeaf`, up to **4** profile grass types can share one leaf as separate patches.

**Streaming stability (play):** when multiple cameras sample vegetation (Game View, LOD pipeline, Scene View), play mode prefers the **play camera** if a sample is farther than ~80 m from the resolved player view. Carpet clear from very high cameras is debounced (~0.45 s). Tree keep radius stays at the outer spawn ring (**1.25×**); movement hysteresis requires both **>1.5 m** step and **>3.5 m/s** before treating the camera as “moving” for shrink logic. Failed carpet spawns bail out before allocating throwaway GameObjects.

**Imported tree colliders + shadows:** spawned trees get trunk `MeshCollider` + `TreeTrunk` (see above). Foliage / alpha-cutout leaf cards set `CastShadows = false` so the shadow pass does not draw solid quads. `MeshFilter.SourceNodeName` helps classify trunk vs foliage after import collapse.

**Surface sculpting:** `NotifySurfaceEdit(worldCenter, worldRadius)` removes GPU carpet patches, carpet trees, asset instances, and procedural leaf entries in an angular cone around the brush. Called from `PlanetTerrain` after height/cave edits via `NotifyVegetationSurfaceEdit`.

**Scene / `.scene` load:** `SceneService.LoadFromFile` defers embedding vegetation from the synchronous `.planet` read. `PlanetVegetationSceneLoader` then reads + deserializes each planet asset on a **thread-pool** thread and applies `vegetation` on the **Avalonia UI thread** (spawn still uses existing per-update budgets).

Manual spawn behavior:

- `SpawnNow(false)` / **Spawn Vegetation (Scene View)**:
  - with `FullBiomePopulate = true`, performs full biome population across renderable leaves
  - with `FullBiomePopulate = false`, follows near-camera streaming constraints
- `SpawnNow(true)` / **Respawn (Clear + Spawn)**:
  - clears tracked generated entries first, then runs the same mode rules above

Profile-backed data source:

- `Assets/Biomes/vegetation-profiles.json` (also `Standard Assets/Biomes/vegetation-profiles.json`)
- multiple grass/tree item entries per profile with per-item:
  - model path
  - weight
  - density multiplier
  - scale multipliers
- built-in ids: `Default`, `Universal`, `Forest`, `Grassland`, `Desert`, `Alpine`, `Tundra`, `Volcanic`, `Ocean`

---

## PlanetLifeStreaming / PlanetFloraSpawner / PlanetScatterRenderer / PlanetFaunaTableBehavior / PlanetVeinDeposit / Asteroid / AsteroidField

Optional Environment companions on the planet root. Graph compile binds flora/scatter/fauna tables when the components exist. `PlanetAmbientAudio` is **auto-added** when `AmbientSoundscape` nodes compile.

| Type | Role |
|------|------|
| `PlanetLifeStreaming` | Shared 18×18 face/UV cell keys with vegetation. `BindRecipe` holds fauna / underwater-life / vein / **landmark POI** tables. Landmarks: pad-aligned spawn, `SeatLandmarkOnCrust`, auto `VegetationClearZone`, roof shelter for precip, `EnsureLandmarkColliders` + **`LandmarkSolid`** |
| `PlanetFloraSpawner` | Caps unique imported tree mesh paths (`MaxUniqueMeshes`, default 24) so the FBX template cache does not thrash |
| `PlanetScatterRenderer` | Stores scatter recipes and renders model rocks via GPU instancing (`GPUMesh.DrawInstanced`, `Standard.vert.glsl` `uInstanced = 1`, 48-byte packed instance buffer). `PlanetVegetationSystem` registers spawned rocks on the GPU path (no per-rock `GameObject` when a model is available). Caps: `512` on Xbox UWP / `1024` default on desktop (`MaxInstances` up to `2048` on desktop). Legacy `Instances` / `TryAddInstance` remain for prefab fallbacks; `RemoveNearest` / `RemoveGpuInstance` drop bookkeeping when rocks despawn |
| `PlanetFaunaTableBehavior` | Play-mode fauna spawner: imports `{Species}_Rig.fbx`, binds Idle/Walk clips, places herds on the stand surface by biome layer density. One animal of each species per streaming cell; animals outside the camera cell ring are removed. `UnderwaterLife.FishDensity` scales aquatic spawns. Locomotion uses `StandRadiusGrid`; capsule casts vs **`LandmarkSolid`** block walks through buildings |
| `PlanetVeinDeposit` | Marker on a spawned vein. `ResourceId`, `Amount` (default 4), and `TryHarvest`. An empty marker is removed. Harvest does not dig the crust |
| `Asteroid` | Rock mesh whose `Seed` picks a shape family (potato, shard, slab, chunk, lobes, or broken face) and a surface tint. `BaseTexture` and an `Ores` list. Each ore has `OreId`, `TexturePath`, `Amount`, `MaxAmount`, and `Coverage`. Ore textures are painted onto the base and the patches shrink as ore is removed. `TryMine(oreId, amount)` returns the units taken. `TryMineAt(localPoint, amount)` and `TryMineWorld(worldPoint, amount)` mine the ore under that spot and return `AsteroidMineResult` (`OreId`, `Amount`, `Remaining`, `AsteroidDepleted`). `Mine(amount)` takes the ore with the most units left. `Mined` fires with that result. `DestroyWhenDepleted` removes the rock when every ore is empty |
| `AsteroidField` | Spawns `Count` (default 48) runtime asteroids inside `FieldRadius` (default 80). Sizes follow a curve from `MinRadius` (default 0.35) to `MaxRadius` (default 16), so most rocks are small and a few are large. Each rock gets its own seed, shape family, tint, craters, and rotation. Shared `BaseTexture` and an ore template. Spawned rocks are not saved with the scene. After the field is showing, inspector edits wait 15 seconds from the last change before the rocks are rebuilt. Remeshing destroys the previous runtime rocks so their colliders leave the physics world. `Respawn` rebuilds immediately |
| `VegetationClearZone` | Clears GPU grass and streamed trees in a world-space circle around the object (campfires, buildings). `Radius` 0.25–100 m; bumps `Version` when resized |
| `PlanetAmbientAudio` | Biome/day/night/underwater looping ambient crossfade from `AmbientSoundscape` graph recipes (dual `AudioSource`, 0.25 s polls) |

---

## PlanetAmbientAudio

Auto-attached companion on the planet root when biome graph compile produces `AmbientSoundscape` recipes (`PlanetTerrain.ApplyGraphResult`). Duplicate manual adds remove themselves in `OnEnable`.

| Property / state | Type | Description |
|------------------|------|-------------|
| `Soundscapes` | `AmbientSoundscapeRecipe[]` | Read-only compiled table (`ApplyRecipes` from graph compile) |

**Behavior:**
- Polls every **0.25 s** for local biome, underwater state, and day/night
- Selects the best-matching soundscape and crossfades between two looping voices (recipe `CrossfadeDuration`, default **2.5 s**)
- Chooses among biome, day, night, and underwater clip paths on the matched recipe

Graph **`AmbientSoundscape`** nodes define biome filters, volume, crossfade, and project-relative audio clip paths.
