# Game Engine — Physics and Collision

## Overview

The engine provides a collision detection system with colliders, a character controller, rigidbody simulation, a collision world for runtime physics queries, and raycasting. Physics interactions are processed during `FixedUpdate` in the game loop. The system supports both flat-world physics and planet-relative gravity/grounding through `PlanetTerrain`.

---

## Architecture

```
Scene Graph (GameObjects)
    │
    ▼
Colliders (BoxCollider, SphereCollider, CapsuleCollider, MeshCollider, PlanetCollider)
    │ registered in
    ▼
CollisionWorld (central registry)
    │ uses
    ├─► BVH (Bounding Volume Hierarchy for spatial acceleration)
    │ queried by
    ├─► CharacterController (per-frame ground/wall/ceiling detection)
    ├─► PlayerMovement (input → CharacterController.Simulate)
    ├─► RigidbodyPlayer (physics-based player movement)
    ├─► PlanetTerrain (planet surface sampling + active planet registry)
    ├─► Physics (static API for scripts)
    └─► SceneView (raycasting for object selection)
```

---

## Collider Types

All colliders inherit from the `Collider` base class and implement `GetWorldAABB()` for broad-phase collision detection. `Collider.ClosestPoint(worldPoint)` returns the nearest point on the collider: solid shapes (box, sphere, capsule) return the point itself when it is inside, mesh colliders return the nearest **surface** point, and other colliders clamp to their AABB.

### BoxCollider
An oriented box: `Center`/`Size` are in local space; the box follows the GameObject's world rotation and lossy scale. Queries treat it as an oriented box (OBB), not as its world AABB.

| Property | Type      | Default     | Description                        |
|----------|-----------|-------------|------------------------------------|
| `Center` | `Vector3` | `(0, 0, 0)` | Offset from the Transform origin  |
| `Size`   | `Vector3` | `(1, 1, 1)` | Box dimensions (width, height, depth) |

**Methods:**
- `GetWorldBox()` — world-space `OrientedBox`: centre = local `Center` through the world matrix, half extents = `Size * 0.5 * LossyScale` per axis, rotation = `Transform.WorldRotation`
- `GetWorldAABB()` — AABB enclosing the oriented box (computed from the box axes, no allocation)
- `ClosestPoint(worldPoint)` — closest point on/in the oriented box

**`OrientedBox`** (`Game_Engine.Core.Physics`) is the shared OBB math: `ClosestPoint`, `Contains`, `Raycast` (face normal of the hit face), `OverlapsSphere`, `GetAabb`, `Intersect(a, b, out normal, out depth)` (15-axis SAT; `normal` points from `b` toward `a`, moving `a` by `normal * depth` separates them), `IntersectSphere` (normal from box toward sphere centre), `IntersectTriangle`, `Sweep` / `SweepTriangle` (swept SAT) and `RaycastRounded` (exact sphere-cast vs box). Under a non-uniformly scaled, rotated parent (skew) the OBB is an approximation.

**Use cases:** Walls, floors, crates, doors, platforms, trigger zones.

### SphereCollider
A sphere in local space.

| Property | Type      | Default     | Description                        |
|----------|-----------|-------------|------------------------------------|
| `Center` | `Vector3` | `(0, 0, 0)` | Offset from the Transform origin  |
| `Radius` | `float`   | `0.5`       | Local radius; the world radius is scaled by the largest absolute lossy-scale axis |

**Methods:** `GetWorldSphere(out center, out radius)`, `GetWorldAABB()`, `ClosestPoint(worldPoint)`.

All `Physics` / `CollisionWorld` queries test spheres exactly. Rigidbody/CharacterController contact resolution for spheres is owned by those components (see their sections).

**Use cases:** Balls, pickups, projectiles, round trigger zones.

### CapsuleCollider
A capsule shape (cylinder with hemispherical caps), primarily used for character controllers.

| Property    | Type      | Default     | Description                        |
|-------------|-----------|-------------|------------------------------------|
| `Center`    | `Vector3` | `(0, 1, 0)` | Offset from the Transform origin  |
| `Radius`    | `float`   | `0.4`       | Capsule radius (minimum: 0.0001)   |
| `Height`    | `float`   | `2.0`       | Total height including caps (clamped to >= 2 × Radius) |
| `Direction` | `Axis`    | `Y`         | Up axis: `X`, `Y`, or `Z`         |

**Methods:**
- `GetLocalCapsule(out Vector3 a, out Vector3 b, out float r)` — returns the two capsule segment endpoints and the clamped radius
- `GetWorldAABB()` — computes world-space AABB with non-uniform scale support
- `GetWorldCapsule(out a, out b, out radius)` — world segment and radius used by queries
- `ClosestPoint(worldPoint)` — closest point on/in the capsule

**Clamping:** The height is always clamped to be at least `2 × Radius`, ensuring the capsule doesn't degenerate.

**Use cases:** Player characters, NPCs, cylindrical objects, bipedal entities.

### MeshCollider
Uses the actual mesh geometry for precise triangle-based collision detection.

| Property               | Type           | Default | Description                              |
|------------------------|----------------|---------|------------------------------------------|
| `TargetPaths`          | `List<string>` | `[]`    | Scene paths to target MeshFilters        |
| `BindToTargetTransform`| `bool`         | `true`  | Use target's world Transform for collision |
| `Mesh`                 | `Mesh`         | `null`  | Manual override collision mesh           |

**Target path format:** `"path/to/GameObject#mf:ordinal"` where `ordinal` distinguishes multiple MeshFilters on the same object.

**Methods:**
- `AddTarget(MeshFilter)` / `RemoveTarget(MeshFilter)` / `ClearTargets()` — manage collision targets
- `TargetMeshesWorld()` — **non-allocating** struct enumeration of `(Mesh mesh, Matrix4x4 world)` pairs: `foreach (var (mesh, world) in mc.TargetMeshesWorld())`. Use this in per-frame code.
- `EnumerateTargetMeshesWorld()` — same pairs as an `IEnumerable` (allocates an iterator; kept for compatibility)
- `GetWorldAABB()` — computes the union AABB of all target meshes (cached per frame)
- `ClosestPoint(worldPoint)` — closest point on the mesh surface (spatial-index search, no interior test)

**Fallback:** If no targets are specified, uses all `MeshFilter` components on the same GameObject.

**Target resolution:** `TargetPaths` are resolved to `MeshFilter`s at most once per frame (re-run immediately when `TargetPaths` changes, through `AddTarget`/`RemoveTarget`/`ClearTargets`, or while some path is still unresolved). Renaming a target GameObject is picked up on the next frame.

**Planet exception:** `MeshCollider` instances under a `PlanetTerrain` ancestor are **omitted** from the physics broadphase (the planet heightfield / crust APIs own grounding). Exceptions:

- **`TreeTrunk`** — streamed tree trunk meshes block the player capsule.
- **`LandmarkSolid`** — biome-streamed landmark buildings (walls, floors, window glass) parented under the planet keep **every** child `MeshCollider` in the static BVH. Register/unregister invalidates the BVH for that frame.

`ColliderQueries` uses full triangle tests on landmark meshes (walkable-slope skipping does not apply to `LandmarkSolid` hosts).

**Use cases:** Complex static geometry (buildings, terrain, irregular shapes, level architecture).

### PlanetCollider
Planet broad-phase collider shell for planetary worlds.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `RadiusOverride` | `float` | `0` | Manual override for collider radius (0 = derive from `PlanetTerrain`) |

**Purpose:** Supplies a stable world-space AABB and visual shell bounds for planets.

**Important:** `PlanetCollider` is **broad-phase only**. Outer-crust walking uses `SampleStandWorldRadius` / `SampleCollisionRadius` (height cubemap + dig deltas). Caves use `SpherecastGameplay` / `RaycastDensityGameplay` (and `ResolveDensityPenetration`). `SampleSurfaceRadius` is the outermost crust only (water, orbit, gizmos) — not interior contact. See [Planet System](13_Planet_System.md).

---

## CharacterController

A physics-based movement controller that handles gravity, ground detection, slope limiting, step climbing, coyote time, and continuous collision detection. It does **not** use rigid body dynamics — instead it uses a **sweep-and-slide** collision resolution approach.

### Properties

| Property               | Type    | Default | Description                             |
|------------------------|---------|---------|-----------------------------------------|
| `UseGravity`           | `bool`  | `true`  | Apply gravity to vertical velocity      |
| `Gravity`              | `float` | `9.81`  | Gravity acceleration (m/s²)             |
| `JumpHeight`           | `float` | `1.2`   | Jump height in meters                   |
| `StepUpMax`            | `float` | `0.5`   | Maximum step height to auto-climb       |
| `GroundSnapDistance`   | `float` | `0.7`   | Distance to snap character to ground    |
| `WallPush`             | `float` | `0`     | Lateral force to push away from walls   |
| `MaxSlopeAngleDeg`     | `float` | `55`    | Maximum walkable slope angle (degrees)  |
| `CoyoteTimeSeconds`   | `float` | `0.12`  | Grace period after leaving ground edge  |
| `FallbackCapsuleRadius`| `float` | `0.35`  | Capsule radius if no CapsuleCollider    |
| `FallbackCapsuleHeight`| `float` | `1.8`   | Capsule height if no CapsuleCollider    |
| `UnstickIgnoreHuge`    | `bool`  | `true`  | Ignore oversized colliders in unstick   |
| `UnstickMaxExtent`     | `float` | `5`     | Max collider extent for unstick checks  |
| `UnstickSkipIfInside`  | `bool`  | `true`  | Skip unstick if fully inside a collider |
| `PushForce`            | `float` | `3.0`   | Force applied to pushed Rigidbody objects |

### Read-Only Runtime State
| Property          | Type      | Description                        |
|-------------------|-----------|------------------------------------|
| `IsGrounded`      | `bool`    | Whether the character is touching ground |
| `GroundNormal`    | `Vector3` | Surface normal of the ground below |
| `VerticalVelocity`| `float`   | Current vertical velocity (+up)    |
| `CapsuleRadius`   | `float`   | Resolved capsule radius            |
| `CapsuleHalfCylinder` | `float` | Half the cylinder portion height |

### Trigger Events
| Event | Description |
|-------|-------------|
| `OnTriggerEnter(Collider)` | Fired when entering a trigger volume |
| `OnTriggerStay(Collider)` | Fired each frame while inside a trigger |
| `OnTriggerExit(Collider)` | Fired when leaving a trigger volume |

### Simulation Pipeline

The `Simulate(Vector3 desiredHorizontalDelta, bool jump)` method runs the full physics step:

```
1. Apply gravity → VerticalVelocity -= Gravity × dt (if UseGravity)
    │
2. Ground detection (5-sample ring probe)
    │ • 5 rays cast downward in a ring pattern (radius = CapsuleRadius × 0.6)
    │ • Ring radius minimum: 0.05f
    │ • Ray start offset: StepUpMax + 0.002 (minimum 0.2)
    │ • Ground tolerance: ±0.02 units
    │
3. Ceiling detection (upward raycast)
    │ • Prevents upward movement through ceilings
    │ • Resets VerticalVelocity to 0 on ceiling hit
    │
4. Jump evaluation
    │ • Checks IsGrounded OR within CoyoteTimeSeconds
    │ • Jump velocity = sqrt(2 × Gravity × JumpHeight)
    │
5. Continuous Collision Detection (CCD_AdvanceAndSlide)
    │ • Step length: CapsuleRadius / 4 (minimum 0.01)
    │ • Max iterations: 4
    │ • Skin thickness: radius × 0.2 (minimum 0.01)
    │ • Slides along surfaces on collision
    │
6. Horizontal AABB unstick
    │ • Resolves penetrations with world colliders
    │ • Skips huge colliders if UnstickIgnoreHuge is true
    │
7. Wall detection (forward raycast)
    │ • Applies WallPush force if configured
    │ • Slope normal threshold: 0.45 (ignores floors/ceilings)
    │
8. Rigidbody push
    │ • Applies PushForce to contacted Rigidbody components
    │
9. Trigger detection
    │ • Detects Enter/Stay/Exit transitions for trigger colliders
    │
10. Final position update → Transform.Position
```

### Terrain Integration
The CharacterController uses the terrain's O(1) `SampleHeightWorld()` for ground detection on heightmap terrain surfaces. On `PlanetTerrain` it uses **surface mode** + `SampleCollisionRadius` on the outer crust, and gameplay density probes underground. Per-frame caches of terrain objects and other colliders are maintained. Terrain `MeshCollider` objects are explicitly skipped in ray-triangle tests — only the heightmap lookup is used.

**MeshCollider detail:** On each `Terrain`, the **`MeshFilter`** keeps a **full-resolution** mesh for editor picking. The **`MeshCollider`** may use a **subsampled** mesh when **`CollisionLodStep` > 1**, reducing physics triangle count without affecting `SampleHeightWorld`.

**TerrainStreamer:** For streamed tiles, **`CollisionRingRadius`** can disable **`MeshCollider`** on outer tiles while leaving rendering enabled; grounding still uses height sampling where applicable.

**Requires:** CapsuleCollider (auto-added via `[Require]`)

---

## Triggers and `TriggerVolume`

### `Collider.IsTrigger`

Any `BoxCollider`, `CapsuleCollider`, or `MeshCollider` can set **`IsTrigger`**. Trigger colliders are listed in `PhysicsCache.TriggerColliders`, are skipped by `CollisionWorld` contact resolution, and do not generate blocking collision response. Overlaps are detected by **`CharacterController`** and **`Rigidbody`** using AABB tests against trigger volumes.

### `Behavior` callbacks (Unity-style)

When a body overlaps a trigger, the engine invokes **`OnTriggerEnter`**, **`OnTriggerStay`**, and **`OnTriggerExit`** on **every enabled `Behavior`** on **both** GameObjects: the listener’s collider side receives `other` = the trigger collider, and the trigger’s GameObject receives `other` = the listener collider. Existing **`Rigidbody` / `CharacterController` C# events** (`OnTriggerEnter` etc.) still fire as well.

Implement gameplay by overriding these virtual methods on your scripts, or add a **`TriggerVolume`** component for inspector-driven presets.

### `GameObject.Tag` and `GameObject.Layer`

**Tag** is a string (default `Untagged`). **Layer** is an integer **0–31**. Named layers and the **collision matrix** live in **`PhysicsLayers`** (Settings → **Physics Layers…**, file `ProjectSettings/physics.layers.json`). `TriggerVolume` can filter with **`LayerMask`** (bit mask) and optional **`TagFilter`**, and also respects the collision matrix.

### `TriggerVolume` component

Add **`TriggerVolume`** (Physics category) on the same GameObject as a **trigger** collider. Configure:

| Field | Role |
|--------|------|
| **Preset** | `Custom`, `DamageZone`, `Checkpoint`, `SceneLoad`, `Activation` |
| **LayerMask** | If not zero, only overlapping objects whose **Layer** bit is set are handled |
| **TagFilter** | If non-empty, overlapping object’s **Tag** must match exactly |
| **OneShot** | After the first qualifying **Enter**, the `TriggerVolume` behavior disables itself |
| **CooldownSeconds** | Minimum time between **Enter** handling |
| **DamagePerSecond** | `DamageZone` only: applied on **Stay** to `IDamageable` on the **other** object |
| **PlayerTag** | `Checkpoint` only: tags that may set the checkpoint (default `Player`) |
| **SceneName** | `SceneLoad` preset: argument to `SceneManager.LoadScene` |
| **TargetPathOrName** | `Activation` preset: hierarchy path `Root/Child` or first matching **Name** in the scene |
| **EnableTargetOnEnter** / **DisableTargetOnExit** | Toggle target `GameObject.Enabled` |

**Checkpoint** stores the instigator position in **`CheckpointService`** (`LastCheckpointPosition`, `HasCheckpoint`) for your respawn logic.

### Inspector reactions (no C#)

Under **On enter** / **On exit**, add rows: **Kind** (`LoadScene`, `SetObjectEnabled`, `PublishChannel`), **Primary** string, and **Bool** (for `SetObjectEnabled`). `PublishChannel` raises **`TriggerVolumeSignal`** on **`EventBus`**; subscribe with `EventBus.Subscribe<TriggerVolumeSignal>(handler)` and read **`Channel`**.

### Scene view colors

Trigger wireframes use **blue** (neutral / custom / scene load / activation), **red** (`DamageZone`), or **green** (`Checkpoint`) when a **`TriggerVolume`** is present on the same GameObject. Solid colliders stay **DeepSkyBlue** as before.

### Limitations

Only objects simulated with **`CharacterController`** or **`Rigidbody`** generate trigger overlap checks today. Mesh trigger tests use **AABB** approximation. For sample damage handling, see **`Health`** in Standard Assets (`IDamageable`).

---

## PlayerMovement

First-person / third-person player controller that integrates input, camera control, and physics via the CharacterController.

### Input Flow
```
Input (WASD + Mouse)
    │
    ▼
PlayerMovement.Update()
    │
    ├─► Mouse look → Camera rotation (pitch ± 89°, yaw)
    ├─► WASD → Movement direction (relative to camera facing)
    ├─► Space → Jump (buffered for JumpBufferSeconds = 0.12s)
    ├─► Shift → Sprint (MoveSpeed × SprintMultiplier)
    │
    ▼
PlayerMovement.FixedUpdate()
    │
    ▼
CharacterController.Simulate(displacement, jump)
    │
    ▼
CollisionWorld → Resolve collisions → Final position
```

### Camera Modes
| Mode | Property | Behavior |
|------|----------|----------|
| **First Person** | `FirstPerson = true` | Camera placed at `FirstPersonOffset` (default: 0, 1.7, 0) relative to character |
| **Third Person** | `FirstPerson = false` | Camera at `ThirdPersonOffset` (default: 0, 1.7, -3.5) with smooth lerp following |

### Jump Buffering
Jump input is buffered for `JumpBufferSeconds` (default: 0.12s). If the player presses Jump while slightly in the air, the jump will execute as soon as `IsGrounded` becomes true. Combined with coyote time on the CharacterController, this provides responsive controls.

**Requires:** CharacterController, CapsuleCollider (auto-added via `[Require]`)

---

## CollisionWorld

`CollisionWorld` is the runtime collision manager. It maintains a registry of all colliders in the scene and provides spatial query methods.

### Collider Registry
All colliders are registered in `_colliders` list. The CollisionWorld collects all active colliders from the scene graph each frame.

### Query Methods

Every query takes an optional `layerMask` (`-1` = all layers) and `QueryTriggerInteraction`. Directions are normalized internally; a zero direction returns no hit.

| Method | Return | Triggers default | Description |
|--------|--------|------------------|-------------|
| `Raycast(origin, dir, maxDist, out hit)` | `bool` | Ignore | Closest hit. Includes heightmap terrain |
| `RaycastAll(origin, dir, maxDist)` | `List<RaycastHit>` | Collide | All hits, **sorted by distance** (new list per call) |
| `RaycastNonAlloc(origin, dir, RaycastHit[] / List<RaycastHit> results, maxDist)` | `int` | Collide | Sorted hits without allocating; the array form keeps the closest `results.Length` hits |
| `SphereCast(origin, dir, radius, maxDist, out hit)` | `bool` | Ignore | Exact vs box/sphere/capsule; includes heightmap terrain |
| `CapsuleCast(p0, p1, radius, dir, maxDist, out hit, …, ignore, skip, slopeUp, walkableSlopeDot)` | `bool` | Ignore | Exact vs box/sphere/capsule; no terrain |
| `BoxCast(center, halfExtents, rotation, dir, maxDist, out hit)` | `bool` | Ignore | Oriented box sweep (swept SAT vs boxes and mesh triangles); no terrain |
| `OverlapSphere(center, radius[, layerMask, triggers])` | `List<Collider>` | Collide | Exact shape test (see below) |
| `OverlapBox(center, halfExtents, rotation)` / `OverlapCapsule(p0, p1, radius)` | `List<Collider>` | Collide | Exact shape tests |
| `OverlapSphereNonAlloc` / `OverlapBoxNonAlloc` / `OverlapCapsuleNonAlloc` | `int` | Collide | `Collider[]` (fills up to its length) or `List<Collider>` (cleared first) |
| `CheckSphere` / `CheckBox` / `CheckCapsule` | `bool` | Collide | Early-out "anything there?" (also true for collider-less terrain) |
| `ClosestPoint(collider, point)` | `Vector3` | — | `Collider.ClosestPoint` |
| `QueryAABB(min, max)` | `List<Collider>` | — | Broad-phase AABB overlap only |
| `AnyOverlap(collider, out other)` | `bool` | — | Exact for box/sphere/capsule pairs and primitive vs mesh triangles; mesh vs mesh uses AABBs |

**`RaycastHit`:** `Point` (contact on the hit surface), `Normal` (surface normal facing the caster), `Distance` (along the normalized direction), `Collider`, `Terrain` (set for heightmap terrain hits), `GameObject` (collider's or terrain's GameObject).

**Exactness and conventions:**
- Box, sphere and capsule colliders are tested as their real shapes (boxes are oriented). Ray/sphere casts use exact closed-form tests (sphere vs box = ray vs rounded box); box vs box uses swept SAT; capsule/box casts against capsules use conservative advancement (contact within ~1e-4).
- A query that **starts inside / overlapping** a box, sphere or capsule reports a hit at `Distance = 0` (normal = separation direction, or `-direction` when undefined).
- Mesh colliders: rays and box casts are triangle-exact; `SphereCast`/`CapsuleCast` keep the existing triangle-plane approximation. Overlaps test the mesh **surface** triangles, so a small sphere fully inside a closed mesh does not overlap it.
- Unknown collider types fall back to their world AABB.

**Heightmap terrain:** `Raycast`, `RaycastAll`/`RaycastNonAlloc`, `SphereCast`, overlaps and `Check*` include enabled `Terrain` components. Rays walk the heightmap cells under the ray and solve each bilinear patch exactly (top surface only; a ray starting below the terrain does not hit it; holes are respected). Sphere casts march the centre (≤ 4 cells per step) on the tangent-plane distance and bisect the contact; overlaps are point-sampled. The hit's `Collider` is the terrain GameObject's `MeshCollider` (always present via `[Require]`), or `null` with `Terrain` set when it has none; a **disabled** terrain `MeshCollider` turns terrain queries off. Overlap lists only report terrains that have a `MeshCollider`. Terrain `MeshCollider`s are not inserted in the BVH (the heightmap replaces their triangles). `PlanetCollider`/`PlanetTerrain` are never included — use the planet density casts. `CapsuleCast` and `BoxCast` do not include heightmap terrain.

### Collision Detection Flow
```
Query (e.g., Raycast)
    │
    ▼
Broad Phase: static + dynamic BVH
    │ • rays / sphere casts walk the BVH with a slab test (node AABB inflated by the radius)
    │ • capsule / box casts and overlaps query the swept / shape AABB
    │
    ▼
Narrow Phase: exact shape tests (ColliderQueries)
    │
    ├─► Box (OBB): slab ray, rounded-box sphere cast, SAT overlap, swept SAT
    ├─► Sphere / Capsule: closed-form ray vs capsule, segment distances
    ├─► Mesh: MeshSpatialIndex + per-triangle tests
    └─► Heightmap terrain: grid walk + bilinear patch solve
```

`ColliderQueries` exposes the narrow phase for single colliders (`Raycast`, `SphereCast`, `CapsuleCast`, `BoxCast`, `Overlap(collider, shape)`, `Overlap(colliderA, colliderB)`, `Cast(shape, dir, maxDist, shape, …)`, `ClosestPointOnMesh`, `RaycastTerrain`, `SphereCastTerrain`, `OverlapTerrain`). `ColliderQueries.Shape` describes a query shape (`Sphere`, `Capsule`, `FromBox`), and `ColliderQueries.TryGetShape(collider, out shape)` converts box/sphere/capsule colliders.

---

## Scene layers and masks

Each `GameObject` has **`Layer`** (0–31), editable in the Inspector next to **Tag**. For physics:

### Named layers + collision matrix (`PhysicsLayers`)

| API | Role |
|-----|------|
| **`PhysicsLayers.GetName` / `SetName` / `NameToLayer` / `GetMask`** | Layer names (defaults: Default, TransparentFX, Ignore Raycast, Player, Environment, Water, UI, Projectile, Enemy, Trigger, …) |
| **`PhysicsLayers.GetCollide` / `IgnoreLayerCollision` / `SetCollide`** | Bidirectional matrix — whether two layers generate body/trigger contacts |
| **`PhysicsLayers.TryLoadFromProject` / `TrySaveToProject`** | `ProjectSettings/physics.layers.json` (editor Settings menu + player bootstrap) |

Default matrix: almost everything collides; **Ignore Raycast (2)** collides with nothing; **UI (6)** ignores Default/Player/Projectile/Enemy. Edit names and pair checkboxes in **Settings → Physics Layers…**; change pairs in code via **`IgnoreLayerCollision`**. The Inspector **Object** section picks a named layer.

### Query masks vs matrix

- **`Physics.Raycast`**, **`RaycastAll`**, **`RaycastNonAlloc`**, **`SphereCast`**, **`CapsuleCast`**, **`BoxCast`**, **`OverlapSphere`/`OverlapBox`/`OverlapCapsule`** (+ `NonAlloc`), **`CheckSphere`/`CheckBox`/`CheckCapsule`** accept an optional **`layerMask`** (`int`) and **`QueryTriggerInteraction`** (`CollisionWorld.QueryAABB` takes only `layerMask`). Casts and `Raycast` ignore triggers by default; `RaycastAll`, overlaps and checks include them by default (`OverlapSphere(center, radius, layerMask, QueryTriggerInteraction.Ignore)` excludes them). Set bit `1 << layer` to include that layer; **`-1`** means all layers (default). Prefer **`Physics.DefaultRaycastLayers`** (excludes Ignore Raycast) for gameplay rays. Use `PhysicsLayerMask.Includes(mask, layer)` if you build masks in code.
- **`Rigidbody` / `CharacterController`** use **`PhysicsLayerMask.PassesCollision(CollisionLayerMask, myLayer, otherLayer)`** = per-body mask **and** the project matrix.
- **`TriggerVolume`** still uses its **`LayerMask`** field (`0` = do not filter by mask); it also requires **`PhysicsLayers.GetCollide`** between the volume and the other object.
- **`CollisionWorld.CapsuleCast`** also accepts optional **`ignore: Collider?`** to skip one collider (for example the caster's own `CapsuleCollider` during planet locomotion sweeps).
- Broadphase uses a **static / dynamic BVH split** (`CollisionWorld.RebuildBroadphaseIfNeeded`): `_staticBvh` caches static/kinematic colliders and their world AABBs and only rebuilds when the static set changes or any static AABB moves beyond `1e-4` (or via `CollisionWorld.MarkStaticBroadphaseDirty()`), while `_dynamicBvh` rebuilds per frame for active non-kinematic `Rigidbody` and `CharacterController` colliders. All queries search both trees. Narrow phase: **mesh colliders** run Möller–Trumbore / per-triangle tests; box, sphere and capsule colliders use exact shape tests (see [CollisionWorld](#collisionworld)). **`PlanetCollider`** is skipped — use `PlanetTerrain` density casts.
- **`Rigidbody.CollisionLayerMask`** and **`CharacterController.CollisionLayerMask`** (default **`-1`**) restrict which layers that body collides against when resolving overlaps, mesh tests, and triggers.

---

## Physics Static API

The `Physics` class provides a Unity-style static convenience wrapper around `CollisionWorld`.

```csharp
// Gravity (settable; reset from PhysicsSettings.Gravity at every Play start)
Vector3 gravity = Physics.Gravity;  // Default: (0, -9.81, 0)

// Raycasting (optional layerMask; -1 = all layers)
int mask = (1 << 0) | (1 << 8); // e.g. Default + Custom8
if (Physics.Raycast(origin, direction, out var hit, maxDistance: 100f, layerMask: mask))
{
    Vector3 point = hit.Point;
    Vector3 normal = hit.Normal;
    float distance = hit.Distance;
    Collider collider = hit.Collider;
}

// All hits, sorted by distance
var hits = Physics.RaycastAll(origin, direction, maxDistance, layerMask: -1);

// Non-allocating variants (reuse the buffers every frame)
static readonly CollisionWorld.RaycastHit[] _hitBuffer = new CollisionWorld.RaycastHit[16];
static readonly Collider[] _overlapBuffer = new Collider[32];
int hitCount = Physics.RaycastNonAlloc(origin, direction, _hitBuffer, maxDistance: 50f);
int nearCount = Physics.OverlapSphereNonAlloc(center, 3f, _overlapBuffer, layerMask: -1, QueryTriggerInteraction.Ignore);

// Sweeps (exact against box/sphere/capsule colliders)
if (Physics.SphereCast(origin, direction, radius: 0.4f, out var sweep, maxDistance: 8f))
    _ = sweep.Point;
if (Physics.CapsuleCast(p0, p1, radius: 0.3f, direction, out var cap, maxDistance: 4f))
    _ = cap.Collider;
if (Physics.BoxCast(center, halfExtents, rotation, direction, out var boxHit, maxDistance: 4f))
    _ = boxHit.Normal;

// Overlap queries (exact shapes)
var colliders = Physics.OverlapSphere(center, radius, layerMask: -1);
var inBox = Physics.OverlapBox(center, halfExtents, rotation);
var inCapsule = Physics.OverlapCapsule(p0, p1, radius: 0.3f);
bool blocked = Physics.CheckSphere(center, 0.5f, layerMask: -1, QueryTriggerInteraction.Ignore);

// Closest point on a collider (the point itself when inside a box/sphere/capsule)
var nearest = Physics.ClosestPoint(someCollider, point);
```

### PhysicsCache
Per-frame caching system for physics queries. Avoids redundant collision tests when multiple systems query the same data within a single frame.

### MeshSpatialIndex
`MeshSpatialIndex` builds a local-space spatial hash of a mesh's triangles (cached per `Mesh` geometry version via `ConditionalWeakTable`). `Rigidbody` mesh resolution queries an expanded world AABB and tests only nearby triangles instead of every triangle in large terrain/building meshes.

---

## Collider Gizmos

In the Scene View, collider wireframes use the **Wireframe** shader in the gizmo GL pass (toggle with the Scene View **Gizmo** control).

| Kind | Color / style |
|------|----------------|
| **Solid colliders** (`IsTrigger` = false) | DeepSkyBlue-style wireframe (box, capsule, mesh, etc.) |
| **Triggers** (generic, no `TriggerVolume`) | Semi-transparent **blue** wire |
| **`TriggerVolume` + DamageZone** | Semi-transparent **red** |
| **`TriggerVolume` + Checkpoint** | Semi-transparent **green** |
| **Other `TriggerVolume` presets** | Same neutral **blue** as generic triggers |
| **MeshCollider** | Full wireframe when triangle count is modest; faint **AABB** overlay when too dense |

Selection outline uses a separate highlight pass.

---

## Raycasting

### Scene View Object Selection
The editor uses raycasting to select objects when clicking in the Scene View:
1. Mouse position is unprojected from screen coordinates to a world-space ray
2. The ray is tested against all mesh **bounding spheres** (broad phase — fast rejection)
3. On bounding sphere hit, the ray is tested against individual **triangles** (Möller-Trumbore algorithm)
4. The closest hit determines the selected object
5. `SelectionService.Set(hitObject)` updates the Inspector, Hierarchy, and gizmo state

### Terrain Raycasting
Terrain tools use a specialized raycast for brush placement:
1. Ray vs triangle mesh (standard Möller-Trumbore against the terrain's full-resolution mesh)
2. **Fallback:** Ray vs horizontal plane at Y=0 (for areas with holes or missing geometry)
3. The hit point determines the brush center for sculpting/painting operations

### Terrain Heightmap Collision (O(1))
For runtime character movement, the engine provides an optimized terrain collision path:

1. The `CharacterController` maintains per-frame caches of terrain objects and other colliders
2. For each terrain, `SampleHeightWorld()` performs O(1) bilinear interpolation of the heightmap grid
3. Returns the exact terrain height and approximate surface normal at any XZ position
4. Non-terrain `MeshCollider` raycasting is performed only against non-terrain objects
5. Terrain `MeshCollider` objects are **explicitly skipped** in the ray-triangle test loop

**Performance impact:**

| Terrain Size | Triangles | Brute-Force | Heightmap O(1) |
|--------------|-----------|-------------|----------------|
| 129 × 129 | ~32K | ~500ms/frame | <1ms/frame |
| 257 × 257 | ~131K | ~2000ms/frame | <1ms/frame |

---

## Fixed timestep and project physics settings

The editor Play mode (`GameView`) and the standalone player (`PlayerSimulation`) share one accumulator, `FixedStepper`. Each rendered frame:

1. The real frame time is clamped to `Time.maximumDeltaTime` (default **0.1 s**) and multiplied by `Time.timeScale` before it is added to the accumulator. The step size stays `Time.fixedDeltaTime`; slow motion runs fewer steps instead of shorter ones.
2. Up to `Time.maximumFixedStepsPerFrame` (default **5**) steps run. Leftover time past that cap is dropped so a slow frame cannot snowball.
3. Each step runs: pending `Start` calls → joints (`PhysicsJoint.SolveAll`) → `Physics2D.Step` → every `FixedUpdate` (rigidbodies integrate here) → fixed coroutines.
4. `Time.fixedInterpolationFactor` (0–1) is set to how far the frame is between the last two steps, and interpolated rigidbodies are posed.

Then `Update` runs with `Time.deltaTime` = the same clamped frame time × `timeScale`. When time is paused or `timeScale` is 0, no steps run.

| `Time` member | Meaning |
|---|---|
| `fixedDeltaTime` | Step length in seconds (get/set; default 1/60). Setting it from a script changes the step immediately; it resets at the next Play. Inside `FixedUpdate` it is 0 while frozen. |
| `fixedTime` / `unscaledFixedTime` | Simulated time including the current step; `fixedFrameCount` counts steps |
| `maximumDeltaTime` | Longest frame time used for `Update` and the accumulator |
| `maximumFixedStepsPerFrame` | Step cap per frame (1–100) |
| `fixedInterpolationFactor` | Progress between the last two fixed steps |
| `inFixedTimeStep` | True while `FixedUpdate` / physics callbacks are running |

**`PhysicsSettings`** (`ProjectSettings/physics.json`, copied into player builds) holds the project defaults, applied at every Play start:

```json
{
  "version": 1,
  "fixedTimestep": 0.016666668,
  "maximumDeltaTime": 0.1,
  "maximumFixedStepsPerFrame": 5,
  "gravity": [0, -9.81, 0],
  "fallbackGroundPlane": true,
  "sleepLinearThreshold": 0.05,
  "sleepAngularThreshold": 2,
  "sleepTime": 0.5
}
```

Missing keys keep their defaults. Change values from code with `PhysicsSettings.Gravity = …; PhysicsSettings.TrySaveToProject();`.

- **`fallbackGroundPlane`** (default `true`, the historical behaviour): a dynamic `Rigidbody` that is touching no collider stops at world **Y = 0** (or the terrain height there). Set it to `false` for space or void scenes, where bodies should keep falling.

---

## Rigid body dynamics

`Rigidbody` integrates in world space, so bodies parented under moving objects simulate correctly. Per fixed step:

- **Gravity:** `Physics.Gravity × GravityScale` (`GravityScale` default 1; 0.15× more under water). Near a planet, gravity points along `-LocalUp` with the planet's sampled strength.
- **Forces:** `AddForce(force, ForceMode.Force | Acceleration | Impulse | VelocityChange)`, `AddImpulse`, `AddTorque` (N·m), `AddForceAtPosition` / `AddImpulseAtPosition` (adds the torque from the lever arm), `GetPointVelocity(worldPoint)`.
- **Rotation:** `AngularVelocity` is world-space **rad/s**. Torque goes through the body's world inertia tensor (`InertiaTensor`, from the collider: box `m/12·(y²+z², x²+z², x²+y²)` with lossy scale, sphere `0.4·m·r²`, capsule approximated as a cylinder). Orientation is integrated as a quaternion (`Transform.WorldRotation`), so there is no gimbal lock. `FreezeRotation` zeroes angular velocity.
- **Contacts with colliders:** box–box uses oriented boxes (SAT), so rotated boxes and ramps report the true contact normal. Box, sphere and capsule pairs use exact shape distance; other pairs use the AABB overlap. Two dynamic bodies split the separation by inverse mass and exchange momentum. Restitution is `max(Bounciness₁, Bounciness₂)`, ignored below **0.5 m/s** so resting bodies settle. Coulomb friction uses `√(f₁·f₂)` between two bodies, and the body's own `Friction` against static colliders.
- **`MovePosition` / `MoveRotation`:** move a body (kinematic or not) to a world pose and wake it.
- **Interpolation:** set `Interpolation = RigidbodyInterpolation.Interpolate` for smooth motion when the frame rate is higher than the fixed rate. The rendered pose is blended between the last two physics poses. Setting the Transform from a script still teleports the body.
- **Sleeping:** a body slower than `sleepLinearThreshold` (m/s) and `sleepAngularThreshold` (deg/s) for `sleepTime` seconds sleeps (skips integration and Stay callbacks). It wakes on `WakeUp()`, a force or torque, a non-zero velocity assignment, joint impulses, or when its Transform is moved. Bodies with a player motor never sleep.

---

## Physics Joints

`PhysicsJoint` (Add Component → Physics) connects this GameObject's `Rigidbody` to another body (`ConnectedBodyPath`, or `ConnectedBody` from code) or to a fixed world point (no connected body: `ConnectedAnchor` is a world position). All joints are solved together at the start of each fixed step with sequential velocity impulses (`PhysicsJoint.SolverIterations`, default 10), using both bodies' masses and inertia tensors. Position drift is corrected by 20% per step. `Anchor` / `ConnectedAnchor` are local to their body and rotate with it; `AutoConfigureConnectedAnchor` places the connected anchor on this body's anchor on the first step.

| Joint Type | Description |
|------------|-------------|
| **Fixed** | Anchors together and relative rotation locked |
| **Hinge** | Anchors together; free rotation around `Axis` only. `UseLimits` (`LimitMin`/`LimitMax`, degrees from the starting angle; read `HingeAngle`) and `UseMotor` (`MotorTargetVelocity` deg/s, `MotorForce` = max torque N·m) |
| **Spring** | Soft distance to `SpringTargetDistance` with stiffness `SpringForce` (N/m) and damping `SpringDamper` (N·s/m) |
| **Slider** | Movement along `Axis` only, no rotation |
| **BallSocket** | Anchors together, free rotation (pendulums, ragdoll shoulders) |
| **Distance** | Rigid rod of length `Distance` (−1 = the distance at the first step); `DistanceIsMaxOnly` makes it a rope |

**Breaking:** `BreakForce` (N) and `BreakTorque` (N·m), 0 = unbreakable. When the constraint force or torque of a step exceeds them, the joint sets `IsBroken`, stops solving, raises the C# event `OnJointBreak` and calls `OnJointBreak(PhysicsJoint, float force)` on every Behavior of the joint's GameObject that implements `IJointBreakHandler`. Read `CurrentForce` / `CurrentTorque` each step; call `Break()` / `Repair()` from code.

```csharp
public class Chandelier : Behavior, IJointBreakHandler
{
    public void OnJointBreak(PhysicsJoint joint, float force) => LogInfo($"chain snapped at {force:0} N");
}
```

---

## Bounding Volume Hierarchy (BVH)

The `BVH` class provides spatial acceleration for collision queries. Instead of testing every collider linearly, the BVH organizes colliders into a tree structure for O(log n) query performance. `CollisionWorld.RebuildBroadphaseIfNeeded()` maintains a **static / dynamic BVH split**:
- **Static BVH (`_staticBvh`):** Holds static and kinematic colliders. Each static collider's world AABB `(Min, Max)` is cached; steady-state frames perform **0 static rebuilds**, rebuilding only when the static collider list changes, any static AABB shifts by more than `1e-4`, or `CollisionWorld.MarkStaticBroadphaseDirty()` is called.
- **Dynamic BVH (`_dynamicBvh`):** Rebuilt once per frame for active non-kinematic `Rigidbody` and `CharacterController` colliders.
- **Diagnostics:** `CollisionWorld.LastStaticColliderCount`, `CollisionWorld.LastDynamicColliderCount`, and `CollisionWorld.StaticBvhRebuildCount` expose broadphase counts and rebuild totals.

**Mesh narrow phase:** After broad-phase AABB overlap, `Rigidbody` uses `MeshSpatialIndex.QueryWorldAabb` for triangle tests. `Mesh.GetLocalBounds()` caches axis-aligned bounds per geometry version for frustum and query expansion.

---

## RigidbodyPlayer

An alternative to `PlayerMovement` that uses Rigidbody physics for a momentum-based feel. Features include:
- **Force-based movement** with configurable ground/air drag
- **Swimming physics** — automatic 3D movement when in a water column (land caves stay dry). On planets, **`SwimOnPlanet()`** runs from `TryGetWaterColumn`: surface float on the waterline, tangent WASD, **Space** up, **Ctrl** dive (look-down + W is not dive). Releasing Ctrl hovers at depth
- **Jump impulse** — physics-driven jumping with buffered input
- **Natural push interactions** — momentum transfer between objects
- **Planet movement** — tangent-plane walk, jump along `LocalUp`, camera `WorldUp` smoothing. Facing and strafe use **`PlanetSurfaceFrame`** (parallel transport + yaw on the local up) so controls do not flip when you walk far around the cube-sphere. On the outer crust, **`MoveGroundedOnPlanet`** keeps the capsule on landmark interior floors (landmark-only downward probes) before rejoining the heightfield. **`StepSurfaceHorizontal`** sub-steps horizontal moves into cliff faces (~0.25 m, up to 16 steps) with slope limits and wall sliding; **`PlanetTerrain.StepEntersTunnel`** blocks steps that would tunnel through solid rock into caves. Walking uses **`SweepAgainstWorld`**: iterative **`CollisionWorld.CapsuleCast`** slides along the tangent move; landmark hits use tighter skin and **`TryStepOntoLandmark`** for door sills up to **`StepUpMax`**
- **Cave-aware grounding** — short `SpherecastGameplay` / `RaycastDensityGameplay` probe along `-LocalUp` after penetration resolve (32 steps / 4 refine). Outer crust uses **surface mode** + `SampleStandWorldRadius` (height cubemap + dig deltas)
- **Heightfield dig walls** — `ResolveDigWallCapsule` probes world points around the capsule (feet/waist/head) via `HeightfieldGap` and shoves laterally until neighbor columns no longer pierce the body. Smooth uphill slopes use a **fitted gradient** so natural hills are not mistaken for dig walls (only excess above the local slope plane is corrected). **Stand easing** smooths chunk LOD / seam jumps on the visible shell mesh. `InvalidateCollisionCache()` clears the stand-radius cache (call after digs; `PlanetTool` does this automatically)
- **First-person eye clearance** — `ResolveHeightfieldEyeClearance` keeps the near plane above dig rims and crater walls using the same heightfield gap tests (not volumetric `ResolveDensityPenetration`, which only pushes radially)

Pair with **`PlanetPlayerSpawner`** for quick play-mode setup (retries spawn up to **12 s** while waiting for renderable leaves), or add manually with `Rigidbody` + `CapsuleCollider`.

See the [Components Reference](03_Components_Reference.md) for full property details.

---

## Planet Physics Integration

The planet pipeline integrates directly with runtime rigidbody and character physics:

1. `Rigidbody` / `CharacterController` find the nearest active `PlanetTerrain` (`FindNearestPlanetCached` — rebind after ~48 m or planet-count change)
2. `LocalUp` is computed from planet center to body position (radial gravity)
3. Gravity is applied along `-LocalUp` (fallback is world `-Y` when no planet is active). When the compiled graph includes **`PlanetPhysics`** nodes, `PlanetConfig.SampleSurfaceGravity` / `SampleAirDragMultiplier` / `SampleJumpHeightScale` modulate gravity magnitude, linear drag, and jump height by biome and normalized altitude zone (defaults: **9.81**, **1.0**, **1.0**). `Rigidbody`, `CharacterController`, and `ParticleEmitter` read these samples each fixed tick
4. **Surface mode** (`RefreshPlanetSurfaceMode`): walk when radial ≥ crust − **6 m**; leave when radial < crust − **10 m** or `CameraBelowCrust`. **`SampleCollisionRadius`** / **`SampleStandWorldRadius`** are the player stand APIs (height cubemap + dig deltas; no per-tick river carve). When a fresh renderable leaf shell is available, stand radius prefers that visible mesh so peaks match collider contact (cubemap bilerp alone can sit below sharp chunk verts). When `HasBaseHeights`, the baked cubemap is used; during an in-flight graph bake, live graph height + scratch dig deltas apply until `ApplySurfaceBakeResult` swaps in the baked map
5. Interior / cave grounding uses `SpherecastGameplay` / `RaycastDensityGameplay` (32 steps / 4 refine) against the **same density field as meshing**. Dig **tunnel mouths** treat the thin shell above bore air as air (not density 0), so the capsule can enter without falling through the roof. Editor brushes keep the 96/10 pick. `ResolveDensityPenetration` pushes the body out of solid. `RigidbodyPlayer` uses a **short** downward probe (capsule height + step-up + ground snap), not a full radial ray to the core
6. On contact, the into-surface velocity component is removed and tangent motion is preserved
7. **Underwater:** `UnderwaterQuery` uses the **local water table** (`SampleWaterSurface`), not a single global sea radius. Planet **movement** starts when the body is in a basin (`TryGetWaterColumn`; lava is not swim water). The **underwater post pass** requires the camera/head ≥ **0.28–0.30 m** under that table and `IsPlanetSubmerged`. Surface float keeps the camera above the mesh (no crust-stand eye snap). Cave air below the crust stays dry. `Rigidbody` preserves underwater state only while actually submerged. See [Planet System — Planet water](13_Planet_System.md#planet-water).

`SampleSurfaceRadius` is **not** used for this contact; it remains the outer-crust radius for water/orbit/atmosphere/vegetation estimates. `PlanetPlayerSpawner` also stands on `SampleCollisionRadius`, not an isosurface that can land in a pit.

`RigidbodyPlayer` uses `Rigidbody.LocalUp` for movement and jumping:
- Movement direction is projected onto the local tangent plane; forward is **`_surfaceForward`** transported with `PlanetSurfaceFrame`, not a fixed world yaw
- Jump impulse is applied along local up
- Camera controllers set `Camera.WorldUp` from smoothed local up to keep horizon alignment stable while traversing curved surfaces

See [Planet System](13_Planet_System.md) for height-cubemap crust, crust-band caves, chunk streaming, and `.planetvox` digs.

---

## 2D physics (XY plane)

`BoxCollider2D`, `CircleCollider2D`, `CapsuleCollider2D`, `PolygonCollider2D`, `EdgeCollider2D`, `Rigidbody2D`, `PhysicsMaterial2D` and the 2D joints (Add Component → **2D**) are stepped by `Physics2D` once per fixed step. Collision uses world-space shapes (world position, world Z rotation, lossy scale — parented colliders follow their parents), `Tilemap` cells with `HasCollision`, GameObject layers 0–31, and the physics collision matrix. `Time.paused` / `timeScale` freeze or scale the step. The 2D Playground player uses gravity so it stands on the bottom collision row.

- **Colliders:** all derive from `Collider2D` (OffsetX/OffsetY, IsTrigger; registry `Collider2D.All`; `WorldCenter`, `WorldAngle`, `GetWorldAabb`, `GetWorldOutline(list)` for gizmos). The offset rotates with the object but is not scaled. `BoxCollider2D` (SizeX/SizeY) follows the world Z angle: at multiples of 90° it stays an axis-aligned box (the original fast path), otherwise it is an oriented box resolved with SAT. `CircleCollider2D` (Radius × the larger world |scale.X|, |scale.Y|). `CapsuleCollider2D` (SizeX/SizeY, `Direction` Vertical/Horizontal). `PolygonCollider2D` (`Points` as `"x,y;x,y;…"` local points, `GetPoints`/`SetPoints`/`GetHull`; concave outlines are wrapped by their convex hull). `EdgeCollider2D` (open polyline `Points`, optional `EdgeRadius`; meant for static ground — each segment collides separately). `BoxCollider2D.All` still lists boxes only.
- **`Rigidbody2D`:** GravityScale, UseGravity, IsKinematic, Drag, Mass, CollisionLayerMask, **FreezeRotation (default on)**, AngularDrag; `Velocity` / `VelocityX/Y`, `AngularVelocity` (**degrees/second**, counter-clockwise), `Rotation` (world Z degrees), `Position` (world XY), `Inertia` (from the collider shape and Mass, about the pivot); `AddForce(Vector2)` (continuous, F/m·dt), `AddImpulse(Vector2)` (instant, J/m), `AddTorque(float)` / `AddAngularImpulse(float)` (mass·u²/s² and mass·u²/s; α = τ / Inertia in rad/s²), `AddForceAtPosition` / `AddImpulseAtPosition(world point)`, `GetPointVelocity`; `IsGrounded`, `IsTouchingCeiling`, `IsTouchingWall`, `Collider`. The pivot (center of mass) is the transform's world origin. Rotation writes the transform's Z (roll) Euler angle and keeps X/Y. If the object has no `Collider2D`, a `BoxCollider2D` is added at play start.
- **Rotation is opt-in:** with `FreezeRotation` on (the default, so existing scenes never start spinning) torques, off-center contacts and joints do not rotate the body; a rotation set on the Transform is still used for collision. Turn it off for tumbling crates, wheels and hinged bodies.
- **`PhysicsMaterial2D`** (component; applies to every collider on its GameObject, static ones included): `Friction` (default 0.4), `Bounciness` (0–1). Per pair: both sides have one → friction √(f₁·f₂), bounciness max(b₁, b₂); one side → its values; none → friction 0 and bounciness 0 (the pre-material behaviour). Bounces slower than `Physics2D.BounceThreshold` (1 u/s) are inelastic so bodies settle.
- **Pipeline:** each fixed step `Physics2D.Step` integrates (gravity, forces, impulses, drag, torque) → solves 2D joints (10 sequential-impulse iterations) → moves/rotates and resolves each body against tilemaps then colliders (deepest tile overlap first, so boxes don't catch on seams) → applies contact impulses → detects trigger overlaps → raises Enter/Stay/Exit by diffing contact pairs with the previous step. Without materials a contact only removes the approaching normal velocity: hitting a ceiling zeroes `VelocityY`; hitting a wall zeroes `VelocityX`.
- **Dynamic vs dynamic:** two non-kinematic bodies exchange momentum by inverse mass (and inertia when rotation is unfrozen) with the pair's bounciness and friction; the overlap is split by mass ratio (the lighter body moves more). Kinematic bodies and `MoveAndSlide` still push only themselves out (they are blocked by colliders) and treat everything else as static.
- **Callbacks** (sent to every Behavior on both GameObjects, once per pair): `OnCollisionEnter2D/Stay2D/Exit2D(Collision2D)` and `OnTriggerEnter2D/Stay2D/Exit2D(Collider2D)`. Exit also fires when a collider is disabled or destroyed; scene clear/load forgets pairs silently. Every 2D trigger is tested against every collider each step, so triggers fire for any collider (static, kinematic, moved by its Transform or a parent, or simulated; trigger-vs-trigger included) overlapping an `IsTrigger` collider.
- **`Collision2D`:** `collider` (null for tilemap tiles), `otherCollider` (the receiver's own), `gameObject`, `rigidbody`, `tilemap`, `IsTilemap`, `point`, `normal` (points toward the receiver), `relativeVelocity` (other − receiver).
- **Queries:** `Physics2D.Raycast(origin, dir, distance, layerMask, QueryTriggerInteraction)` → `RaycastHit2D` (implicit `bool`; `collider`, `tilemap`, `gameObject`, `point`, `normal`, `distance`, `fraction`), `RaycastAll` (sorted), `OverlapBox[All|NonAlloc]`, `OverlapCircle[All|NonAlloc]`, `CheckBox` / `CheckCircle` (include tiles), `OverlapAabb`, `MoveAndSlide(Collider2D, delta, mask)`, `ResetContacts()`. Queries test the exact shapes (rotated boxes, polygons, capsules, edges) and report their true surface normals. Triggers are ignored unless you pass `QueryTriggerInteraction.Collide`.

```csharp
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;

public class Coin2D : Behavior
{
    public override void OnTriggerEnter2D(Collider2D other) => LogInfo($"picked up by {other.gameObject?.Name}");
    public override void OnCollisionEnter2D(Collision2D c) { if (c.IsTilemap) LogInfo("landed on tiles"); }
    public override void FixedUpdate()
    {
        var hit = Physics2D.Raycast(new System.Numerics.Vector2((float)Transform.Position.X, (float)Transform.Position.Y),
                                    new System.Numerics.Vector2(0, -1), 1.1f);
        if (hit) LogInfo($"ground {hit.distance:0.00} below");
    }
}
```

### 2D joints

`DistanceJoint2D`, `HingeJoint2D`, `SpringJoint2D` and `FixedJoint2D` (category **2D**) connect the `Rigidbody2D` on their GameObject to a connected body, or to the world when there is none. They are solved inside `Physics2D.Step` with sequential impulses using the bodies' masses and inertia (no hard-coded stiffness); kinematic bodies act as immovable anchors.

- **Common (`Joint2D`):** `ConnectedBodyPath` (hierarchy path `Root/Child`, falls back to the first object with that name) or `ConnectedBody` from code; `AnchorX/Y` and `ConnectedAnchorX/Y` are offsets from each body's pivot in world units that rotate with the body (not scaled); without a connected body the connected anchor is a world point. `AutoConfigureConnectedAnchor` (Hinge/Fixed default on, Distance/Spring default off) moves the connected anchor onto this body's anchor on the first step after enabling. `EnableCollision` (default off) lets the two connected bodies collide. `BreakForce` / `BreakTorque` (0 = unbreakable): when the last step's `ReactionForce` / `ReactionTorque` exceeds them the joint sets `IsBroken`, stops solving, raises the C# event `OnJointBreak(Joint2D)` and calls `OnJointBreak2D(Joint2D)` on every Behavior of the joint's GameObject that implements `IJointBreak2DHandler`. Disable and re-enable a broken joint to restore it.
- **`DistanceJoint2D`:** `Distance` (`AutoConfigureDistance` measures it on the first step), `MaxDistanceOnly` for a rope.
- **`SpringJoint2D`:** `Distance`, `AutoConfigureDistance`, `Frequency` (Hz, default 2) and `DampingRatio` (0 = none, 1 = critical); stiffness scales with mass so the response is the same for light and heavy bodies. `Frequency` ≤ 0 makes it rigid.
- **`HingeJoint2D`:** pins the anchors; `UseLimits` with `LowerAngle` / `UpperAngle` (degrees, on `JointAngle` = this body's rotation relative to the connected body, measured from the configured pose), `UseMotor` with `MotorSpeed` (deg/s) and `MaxMotorTorque`. Read `JointAngle`, `JointSpeed`, `ReferenceAngle`.
- **`FixedJoint2D`:** keeps anchors together and the relative angle at its configured value.
- Rotating joints (hinge swing, limits, motor, fixed angle) need `Rigidbody2D.FreezeRotation` off on at least one body; with rotation frozen a hinge only holds the anchor position.

```csharp
public class Lamp : Behavior, IJointBreak2DHandler
{
    public override void Start()
    {
        var hinge = GetComponent<HingeJoint2D>();   // ConnectedBodyPath = "Ceiling", BreakForce = 200
        hinge!.OnJointBreak += j => LogInfo($"snapped at {j.ReactionForce.Length():0} N");
    }
    public void OnJointBreak2D(Joint2D joint) => LogInfo("lamp fell");
}
```

Limitations: each body resolves with its first enabled `Collider2D` (extra colliders on a dynamic body act as static geometry for others); tilemaps are never triggers and use their local Transform position; contacts are resolved body by body (no global contact solver), so tall stacks of dynamic bodies can jitter; `EdgeCollider2D` is meant for static geometry; the editor gizmo outlines rotated boxes as their AABB.

## 3D collision callbacks and continuous collision detection

- Override `OnCollisionEnter/Stay/Exit(Collision collision)` on any Behavior on the Rigidbody's GameObject or on the object it hits (a mirrored copy is sent to the other side). **Enter** fires once per contact, **Stay** every fixed step while touching (not while the body sleeps), **Exit** on separation or when the body is disabled/destroyed (kinematic bodies get Exit for all contacts).
- **`Collision`** is never null: `collider` (null for terrain, planets and the Y=0 fallback ground), `gameObject` (the terrain/planet object when available), `rigidbody`, `point`, `normal` (points toward the receiver), `relativeVelocity` (other − receiver), `IsTerrain`.
- Rigidbody C# events: `CollisionEntered`, `CollisionStayed`, `CollisionExited` (`Action<Collision>`). The old `OnCollisionEnter` event (`Action<Collider, Vector3>`) still compiles but is `[Obsolete]` and now fires once on enter instead of every step.
- **Continuous collision detection:** set `Rigidbody.CollisionDetection = Continuous` (Inspector: *Collision Detection*). When one step would move the body more than half its smallest extent, the body's box is swept against box/capsule colliders and a sphere against mesh colliders (`ColliderQueries.SphereCast`); it stops at the first hit and the normal discrete pass resolves the bounce and raises callbacks. `Discrete` (default) is cheaper. CCD does not cover terrain heightfields (already snapped) or planets.

---

## Limitations

The physics system is designed primarily for character movement and collision queries. Current limitations include:

| Limitation | Description |
|------------|-------------|
| **Contacts have no angular response** | Collisions change linear velocity only (bodies don't tip over edges); torque comes from `AddTorque`, `AddForceAtPosition` and joints. Contacts are resolved per body, not by a global solver, so tall stacks can jitter |
| **Sleep islands** | A sleeping body does not wake when the body under it is removed; call `WakeUp()`. Bodies with joints stay awake |
| **Kinematic triggers** | 3D kinematic bodies don't fire trigger callbacks |
| **Limited continuous collision** | CharacterController has CCD; `Rigidbody` CCD (Continuous mode) sweeps boxes/spheres against box, capsule and mesh colliders only |
| **Terrain holes in collision** | Heightmap lookup doesn't account for holes (height is interpolated even over holes) |