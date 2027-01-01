# Game Engine — Editor Guide

## Editor Layout

The editor window contains dockable panels distributed across five dock regions:

```
┌──────────────┬──────────────────────────┬──────────────┐
│  Hierarchy   │   Scene View / Game View │  Inspector   │
│              │                          │              │
│  (scene      │  (3D viewport with       │  (properties │
│   tree)      │   camera controls and    │   of selected│
│              │   terrain editing)       │   object)    │
│              │                          │              │
├──────────────┴──────────────────────────┴──────────────┤
│  Project Panel              │  Console / Animation /   │
│  (file browser)             │  Timeline Sequencer      │
└─────────────────────────────┴──────────────────────────┘
```

### Panel Management
- **Rearrange** panels by dragging their tab headers between regions
- **Float** any panel into a standalone `ToolWindow` via right-click > Float
- **Dock** floating panels back to any region via right-click > Dock To
- **Duplicate** panels with right-click > New Tab (tabs are auto-numbered, e.g., "Scene View (2)")
- **Close** panels via right-click > Close
- **Reset** to defaults with **Window > Reset Layout**
- **Layout presets** — **Window > Layout Presets** saves or restores three named arrangements (**Save Preset 1–3** / **Load Preset 1–3**). Presets are stored on disk so they survive restarts.
- **Project open / layout restore** — dock tabs are reconciled **in place** so existing **Scene View** and **Game View** GL controls (and their `ShaderLibrary` / GPU caches) are not torn down and recreated when opening a project or loading a saved layout.
- Each dock region supports multiple tabs
- Reset Layout opens Scene View and Game View side-by-side by default (separate center hosts for live editing + play testing)

### Settings menu
- **Clear Console on Play** — when enabled (**Settings** menu), all Console tabs are cleared when you enter play mode (useful for seeing only runtime logs).
- **Script editor: line numbers** — toggles the script editor gutter (persisted).
- **Script editor: word wrap** — toggles fixed-column soft wrap in the script editor (horizontal scrollbar hidden; find-match highlights, squiggles, bracket highlights, and indent guides are not drawn while wrap is on). Persisted.
- **Physics Layers…** — names layers 0–31 and edits the collision matrix (saved to `ProjectSettings/physics.layers.json`).
- **Quality Settings…** — quality preset (Low / Medium / High / Ultra / Custom), shadows, shadow cap/cascades/distance, render scale, VSync/frame cap, post-processing master switch, motion blur and sun shaft permissions, default effects for scenes without their own volume, a line saying which post effects run, TAA mode (Legacy vs motion vectors), AO method (SSAO/GTAO), SSR mode (legacy/Hi-Z), FSR upscaler, dynamic resolution, clustered lighting, decals-in-G-buffer, **Color space** (Linear or Gamma; new projects start Linear), per-platform tiers (Desktop/Android/Xbox). Saved to `ProjectSettings/rendering.json` (`"quality"`), applied in Game View and the player. See [04 — Rendering Pipeline](04_Rendering_Pipeline.md#quality-settings) and [Extended quality keys](04_Rendering_Pipeline.md#extended-quality-keys-renderingjson--quality).
- **Audio Mixer…** — group volume/mute; **Save** writes `ProjectSettings/audio.mixer.json` (loaded on project open and player start).
- **Bake NavMesh** — bakes walkable Terrain / MeshFilter / MeshCollider geometry (skips SpriteRenderer and Tilemap quads, objects carrying NavMeshAgent / NavMeshObstacle, and PlanetTerrain planet-wide), removes areas without ceiling clearance for the agent height and erodes the agent radius from edges (see [03 — NavMeshAgent](03_Components_Reference.md#navmeshagent)). Scene View draws the baked overlay. Play auto-bakes if no mesh exists yet.

### Global shortcuts (main window)

These work when the main editor window has focus (with a project open where noted):

| Shortcut | Action |
|----------|--------|
| **F1** | **Guide** — in-editor how-to browser (**Help → Guide**, top-bar **Guide**, palette **Help: Guide**). **Basics** / **Advanced** topics with search; content exists only in that window. |
| **Ctrl+Shift+A** | **Command palette** — fuzzy filter over every command in `CommandRegistry` (editor built-ins such as new panel tabs, save/load scene, compile scripts, plus any commands registered by `EditorExtension` scripts). **Enter** or double-click runs the selection; **Esc** closes; **↓** moves focus from the search box to the list. Matching built-in commands show their global shortcut on the right when one exists. |
| **Ctrl+O** | **Quick open** — fuzzy search project files under the current project root (`.scene`, `.cs`, `.material`, `.mat`, `.prefab`, `.boneanim`, `.shader`, `.shadergraph`, `.biomegraph`, `.blueprint`, common model extensions, and image/texture types including `.psd` / `.psb`; `bin` / `obj` / `.git` are skipped). **Enter** runs the same dispatcher as Project **Open** (see **Selecting vs opening** under Project Panel): Script Editor for `.cs`, unsaved-scene prompt for `.scene`, Inspector for materials / prefabs / models / textures, dedicated tabs for shaders, biome graphs, blueprints, and bone clips; unhandled types may fall through to the OS default handler. Requires an open project. |
| **Ctrl+S** | **Save scene** — same as **Project > Save Scene** (silent save when the scene already has a path). Skipped while keyboard focus is in a **TextBox** or **NumericUpDown** on the main editor window so filters and inspector fields keep normal typing. Requires an open project. |
| **Ctrl+Shift+S** | **Save scene as** — always asks for a new path (**Project > Save Scene As…**). |
| **Ctrl+N** | **New scene** — empty scene (asks to save unsaved changes first; **Project > New Scene**). |
| **Ctrl+P** | **Toggle Play / Stop** — if any Game View is playing, stops every Game panel; otherwise starts **Play** on the first Game panel in dock order (left → center → center secondary → right → bottom). Skipped while focus is in a **TextBox** or **NumericUpDown** on the main window. Same behavior as the palette command **Game: Toggle Play / Stop**. Requires an open project. |
| **Ctrl+Shift+P** | **Pause / Resume** the playing Game panels. |
| **Ctrl+Alt+P** | **Step** one frame while paused. |
| **F5** | **Enter Play** only. While the game runs, F5 is left to the game; stop with **Ctrl+P**. |
| **Ctrl+X / C / V / D**, **Delete**, **Ctrl+A**, **F** | Cut / copy / paste / duplicate / delete / select all / frame the scene selection (also under the **Edit** menu). Skipped while typing in a text field. |
| **Ctrl+Shift+R** | **Reveal selection in Project** — same as the command palette entry **Project: Reveal Selection in Project Panel**. Skipped while focus is in a **TextBox** or **NumericUpDown** on the main window (so inspector numeric fields keep normal typing). Requires an open project. |

The **command palette** (**Ctrl+Shift+A**) also includes **Project: Reveal Selection in Project Panel**, which selects the asset for the current Hierarchy selection in the Project tree (if it maps to a file under the project root).

Built-in palette commands are registered from the main window before `CommandRegistry.SealBuiltins()`; hot-loaded extensions register additional commands afterward, and the palette always reflects the current set when opened.

While any Game View is playing, the main window uses a subtle play-mode tint and a **▶** prefix in the title bar so you can tell edit vs play at a glance. With an open project, a `*` prefix appears before the project name when the scene has unsaved changes (`SceneService` dirty flag).

Closing the main editor window while the scene is dirty (with a project open) shows the same **Save / Don’t Save / Cancel** prompt used elsewhere so you do not lose edits accidentally.

**Project > Recent Scenes** lists scenes you opened recently for the current project (stored in `project.json`, capped at 15). Choosing one loads it with the same unsaved-scene check as **Load Scene**.

### Project hub (startup)

When **Show this hub when the editor starts** is enabled (default), a **Project hub** modal opens the first time the main window is shown. From it you can:

- **Create project** — pick a parent folder and project name (same as **Project > New Project**). Optionally **Include standard assets in new projects**: the editor copies the shipped `Standard Assets` tree from next to `Game_Engine.exe` into your project’s **`Assets/Standard Assets/`** (same layout under the project’s `Assets` folder as in the editor build output). Older projects may still use `Standard Assets/` at the project root; the UI font path checks `Assets/Standard Assets` first, then that legacy location.
- **Open project** — choose a `project.json` manifest.
- **Recent projects** — lists pinned (★) and recent manifests; select a row and click **Open selected**, or double-click a row.

The same dialog is available anytime via **Project > Project hub…** or the command palette entry **Project: Project hub…**.

Checkboxes at the bottom persist to AppData (`editor_settings.json`): whether to show the hub on startup, and the default for including standard assets (that default also applies when you use **Project > New Project…** from the menu bar).

### Opening a project (large scenes)

When a project opens, the editor restores the last scene with an **editor reveal** pass so the **Hierarchy** and **Project** tree can paint before heavy planet work runs. You may see a short **Not Responding** stretch while persisted **EditorScripts** load or while the last scene instantiates; once the tree is populated, work continues in the background.

| Phase | What you see | What is running |
|-------|----------------|-----------------|
| **Scripts & extensions** | Hub closes; window may not repaint yet | Loads the newest `Builds/EditorScripts/EditorScripts_*.dll` (memory stream, no file lock); refreshes extension menus. Recompiles only when sources are newer than the DLL **and** no DLL exists yet, or when a separate stale pass runs after open. |
| **Scene instantiate** | Console: `[SceneLoad] Parsed` / `Instantiated` | Parses `.scene` JSON and creates the hierarchy. **PlanetTerrain** skips full init while reveal is active (`DeferPlanetHeavyInit`). |
| **Hierarchy first** | Hierarchy lists objects; Project shows **Assets/** one level deep | Scene/Game views **clear to a flat gray** (no model import or planet draw). Material rebind is skipped until reveal ends. |
| **Planet setup** | Top-bar bake pill shows load or bake progress | Each planet calls `EnsureInitializedForEditor()` with **async** surface bakes. Missing caches start baking on scene load, including far planets. Vegetation import stays deferred until reveal ends. `.planet` files are **not** rewritten during reveal. |
| **First Scene frame** | Planet and landmarks appear; title stops saying Not Responding | Full GPU scene render after `EditorRevealPending` clears. Large multi-planet scenes can still spend tens of seconds on the first frame (models, landmarks, chunk meshing). |

**Tips:** Expand Project folders only as needed — child folders load **lazily** on expand (see **Project Panel**). After the hierarchy appears, the asset database fingerprint (`ProjectSettings/AssetDatabase.json`) refreshes on a **background** thread. If the UI feels stuck with no hierarchy yet, check the Console for `[MainThread]` lines (`scene render`, `dispatcher`, …).

**Documentation split:** Press **F1** (or **Help → Guide**) for the in-editor **Guide**—short searchable **Basics** / **Advanced** topics meant to be used inside the app. **`02_Editor_Guide.md`** (this file) is the full editor reference: panels, menus, and workflows below.  developers edit copy in `Views/EditorGuideContent.cs` only.

---

## Scene View

The Scene View is the primary 3D editing viewport. It renders the scene using the full GPU pipeline (shadows, PBR materials, terrain splatmaps, particles, water) and provides tools for manipulating objects.

During **editor reveal** (project open or editor scene load), Scene View draws only a **gray clear** so Avalonia can paint the Hierarchy before the first full GPU pass. Game View uses the same gate.

### Camera Controls
| Action          | Input                        | Notes |
|-----------------|------------------------------|-------|
| **Orbit**       | Left-click + drag (Hand tool) or Right-click + drag | Orbits around the focus point |
| **Pan**         | Middle-click + drag or Alt + Left-click + drag | Moves the camera laterally |
| **Zoom**        | Scroll wheel (Shift = fine zoom) | Dolly toward/away from focus |
| **Fly**         | Right-click + drag           | Free camera rotation (FPS-style) |

### Camera Bookmarks
- **Save bookmark**: `Ctrl+1..5`
- **Recall bookmark**: `1..5`
- Saved bookmark data includes target, orbit yaw/pitch, and camera distance.

### Toolbar
The theme-aware toolbar strip provides segmented icon+label tool pills and viewport controls:

| Button     | Function                                         |
|------------|--------------------------------------------------|
| **Hand**   | Navigate only — no object manipulation            |
| **Move**   | Translate selected object along axes              |
| **Rotate** | Rotate selected object around axes                |
| **Scale**  | Scale selected object along axes                  |
| **AA ×2**  | Supersample render at 2× and downsample           |
| **Debug View** | `ComboBox` between **AA ×2** and **View ▾** — live `RenderDebugMode` (`Lit`, `Wireframe`, `Albedo`, `Normals`, `Roughness`, `Metallic`, `Depth`, `SSAO`, `CsmCascades`, `ToneMapCompare`) |
| **View ▾** | View options menu (Grid, Wire, Gizmos, Lighting, Camera Icons, Light Icons, Shadows, Selection Outline, Stats Overlay, 2D). Camera / light icons are Scene View–only: little glyphs at each `Camera` / `Light` with look or shine direction (frustum wires for cameras; range ring / spot cone for point / spot lights) |
| **Stats**  | Live stats text readout                           |

**Debug View** sets `SceneRenderer.DebugViewMode` for Scene View and Game View. Modes map to `uDebugViewMode` in lit passes and `uToneMapCompare` in post. **ToneMap Compare** forces the post stack and shows three horizontal bands in one frame (left = no tone map, middle = Reinhard, right = ACES) with thin vertical dividers. See [04 — Rendering Pipeline](04_Rendering_Pipeline.md#rendering-debug-views-renderdebugmode).

### Transform Gizmos
When an object is selected, colored axis gizmos appear in Scene View (including Hand mode for quick orientation). Transform editing still requires Move/Rotate/Scale tools.
- **Red** = X axis
- **Green** = Y axis
- **Blue** = Z axis

Click and drag an axis handle to constrain movement/rotation/scale to that axis. Gizmos maintain constant screen size regardless of camera distance.

### Transform Shortcuts
- **Tools**: `Q` Hand, `W` Move, `E` Rotate, `R` Scale (while the right mouse button is held these keys fly the camera instead)
- **Local/World toggle**: `L` (toggles gizmo local-space mode)
- **Axis lock**: `X`, `Y`, `Z` (press same key again to clear lock)
- **Precise numeric transform**: `Ctrl+Shift+T`

### Collider Gizmos
Toggle the Gizmo button to show/hide collision shape wireframes in the scene:
- **BoxCollider** — green wireframe cube
- **CapsuleCollider** — green wireframe capsule with hemisphere caps
- **MeshCollider** — green wireframe of the collision mesh

### Object Selection
Click on an object in the Scene View to select it:
1. Mouse position is unprojected into a 3D ray
2. Ray is tested against mesh bounding spheres (broad phase)
3. On hit, ray is tested against individual triangles (Moller-Trumbore)
4. Closest hit determines the selected object
5. `SelectionService.Set()` updates the Inspector, Hierarchy, and gizmo state

**Overlapping objects:** clicking again at the **same screen pixel** (within a short time window) **cycles** through other objects hit by that ray, so you can reach items behind the front-most mesh without nudging the camera.

**Box (marquee) selection:** with the Move / Rotate / Scale tool, left-drag on empty space to draw a selection rectangle; objects whose origin falls inside it are selected (hold **Ctrl** or **Shift** to add to the current selection). A plain click on empty space clears the selection. **Ctrl+A** selects every visible scene object. Gizmos always pivot on each object's own origin (there is no Pivot/Center toggle).

**Ctrl+Click** toggles an object in the multi-selection. **Ctrl+C / Ctrl+V / Ctrl+D / Delete** copy, paste, duplicate and delete the selection; every one of these is a single undo step.

`F` frames the selected object in Scene View. Framing uses a short smooth camera transition.

### Importing models and prefabs (drag and drop)
Drop assets from the **Project** panel (or the OS file manager) onto the Scene View viewport to add them to the open scene:

| Drop | Result |
|------|--------|
| **3D model** (FBX, OBJ, glTF, GLB, DAE, …) | Imports via the model pipeline and parents the root under the scene (same path as **Hierarchy → Create → Import Model**) |
| **`.prefab`** | Instantiates the prefab at the scene root |

Dropped objects are selected after import when possible. For a read-only preview and **Import into Scene** without drag-drop, single-select the model in Project (see **Asset inspector mode**).

### Gizmo snapping
Toggle **Snap** in the Scene toolbar (or **Ctrl+G**); set the steps in the **▾** menu next to it:
- **Move:** world units (default 0.5)
- **Rotate:** degrees (`SnapAngleDegrees`, default 15)
- **Scale:** multiplier increments (`ScaleSnapIncrement`, default 0.1)

Hold **Ctrl** while dragging to invert snapping temporarily. Settings are saved in editor preferences. Each Move, Rotate or Scale drag — including a multi-object drag — is one undo step.

### 2D mode
Toggle **2D** in the Scene toolbar (or **View ▾ → 2D**) for an orthographic view of the XY plane; the camera sits at +Z looking down −Z.
- **Zoom:** mouse wheel, toward the cursor (Shift = fine). The orthographic size follows the zoom and is clamped.
- **Pan:** right-, middle- or Alt+left-drag (left-drag with the Hand tool), or WASD. There is no orbit in 2D.
- **Frame:** **F** fits the selection's bounds (an empty Tilemap frames its grid).
- A 2D grid on the XY plane replaces the 3D grid. The Z gizmo axis is hidden and the **Rotate** tool becomes a ring around Z.
- Leaving 2D restores the previous 3D camera exactly. 2D center and zoom are saved per project (`viewsettings.json`).

### Tilemap painting
Select a **Tilemap** and choose a tool in its Inspector — **Brush**, **Eraser**, **Box**, **Picker** or **Off** — or toggle **Tile Paint** in the Scene toolbar.
- Pick a tile from the palette (cut from `TilesetPath` using `TilesetColumns` × `TilesetRows`; numbered buttons if the image can't load) or type a tile id.
- Tick **Collision on painted tiles** to mark painted tiles solid for Physics2D.
- Left-drag in the Scene View to paint (fast drags fill gaps). **Shift** = erase. **Box** drags a rectangle with a preview (Shift = erase it). **Picker** copies a cell's tile id and collision flag, then switches to Brush.
- Right/middle-drag still pans, **Esc** leaves paint mode, and left-click does not select objects while painting (use the Hierarchy).
- Each stroke or box is one undo step. **Clear**, **Fill All** and **Resize** (Grid W/H) are also undoable. Painting is clamped to the grid; Resize removes tiles outside the new bounds (undo restores them).
- Tiles are saved with the scene (`TilesData`). The grid uses the tilemap's local position only (parent rotation/scale is ignored, matching `Tilemap.WorldToGrid`).

### Terrain Editing
When a Terrain is selected, the Scene View enters terrain editing mode:
- A circular brush indicator follows the mouse on the terrain surface
- 10 brush tools are available in the Inspector (see Terrain System doc)
- Left-click applies the tool, right-click applies the inverse
- Brush strokes auto-save terrain data on mouse release (to the terrain’s `.terrain.json` / `.terrain.bin` asset path)

### Planet Terrain Editing
When a GameObject with `PlanetTerrain` is selected and a planet brush is active, Scene View paints the planet field (not an XZ heightmap):
- Inspector **Planet brushes (Scene View)**: **Dig**, **Build**, **Smooth**, **Flatten**, plus **Radius**, **Strength**, and **Falloff**
- A ring gizmo follows the mouse on the pick surface (camera ray → `PlanetTerrain.Raycast`; tunnel mouths fall through to density)
- Left-drag applies the tool; right-drag or **Shift** inverts Dig/Build
- Mouse-up saves edits via `SaveVoxelEdits()` to the **`.planetvox`** sidecar next to the `.planet` (atomic write + `.bak` fallback)

**Interior fly-cam:** Scene View runs planet LOD every frame. When the camera is inside the crust, chunk budgets rise so cave walls refine around you (not only when orbiting the outer surface).

**Graph bake cache:** first compile of a large biome graph can take minutes; results are cached under `Library/Cache/PlanetBake/` and reused when recipe hash / seed / radius match. Digs always come from `.planetvox`, not the bake cache. Editor scene load starts every planet’s surface bake or cache load, and the top bar shows the running bake with percent done and time left. It keeps going through Play and Stop, and resumes from its finished faces after an editor restart. Play still waits to bake a far planet that has no saved bake until the player approaches it.

Play-mode **PlanetTool** (Standard Assets): LMB dig / RMB build along the **Game View camera screen ray** (`RaycastDigTarget` → `DigSphere` with look + hit normal). `[` `]` radius; `-` `=` strength.

- **Dig down** — lowers the height cubemap; shell preview updates on the same frame (see [Planet System — dig routing](13_Planet_System.md#dig-edits-and-planetvox))
- **Dig sideways in a shallow pit** — terraces the wall outward (pit widens)
- **Dig into a tall cliff face** — carves a roofed **tunnel** in the crust-band occupancy field; entrances punch the visible shell mesh
- Strokes call `SaveVoxelEdits()` and refresh player collision (`InvalidateCollisionCache`). Custom gameplay tools should pass **dig direction** and **surface normal** into `DigSphere` the same way **PlanetTool** does

---

## Game View

The Game View shows the game as it would appear to the player, rendered through the first enabled Camera component in the scene. It stays dark until Play. While the scene is open and Play is stopped, Scene View loads the whole planet shell so you can inspect it there.

During Play mode, Scene View remains live and renders the same runtime world from the editor camera (throttled preview, ~**0.45 s** between full renders while Game View is playing). **Planet chunk LOD split/merge is owned by Game View during Play** — Scene View does not drive quadtree updates while playing, which keeps chunk stitching stable when switching focus or taking screenshots.

While Game View is playing, Scene View also skips the heaviest planet-only passes (shadow map, atmosphere shell, cloud shell, planet leaf shadows) so dual-view editing stays responsive. Game View keeps the full pipeline.

**Main-thread stalls:** if the UI or game loop freezes for more than ~**1 s**, `MainThreadWatch` logs which section was active (`game update`, `game render`, `scene render`, …) to the console — useful when digging or loading planets feels hung without a crash dialog.

### Play Controls
The theme-aware Game View toolbar provides transport, viewport aspect, audio, and shadow controls:

| Control      | Function                                                                 |
|--------------|--------------------------------------------------------------------------|
| **Play**     | Start or resume the game (runs Awake → Start → Update loop)              |
| **Pause**    | Pause the game loop (freezes Update/FixedUpdate)                         |
| **Stop**     | Stop and restore the scene to its pre-play state                         |
| **Step**     | Advance a single fixed + update frame (pauses first if currently playing)|
| **Aspect**   | Viewport aspect ratio preset (`Free`, `16:9`, `16:10`, `4:3`) with centered letterboxing |
| **Mute**     | Toggle master game audio mute (`AudioMixer.Master.Muted`)                |
| **Shadows**  | Toggle shadow rendering in Game View                                     |

### Play Mode Lifecycle

**When you press Play:**
1. If entering Play from **Stop** or project scripts are newer than the last `EditorScripts_*.dll`, they are compiled first. Compile errors show a dialog and **cancel Play**
2. After a successful compile (or Stop → Play), `ScriptTypeReload.RematerializeScene()` rebuilds script instances from the newest DLL without reloading the scene file
3. The current scene graph is serialized to a JSON snapshot (including material texture data)
4. All Behaviors receive `Awake()` then `Start()`
5. The game loop begins:
   - `Update()` runs every frame
   - `FixedUpdate()` runs at fixed time intervals (physics)
   - `LateUpdate()` runs after all Update calls
6. Input is routed to the game (WASD, mouse look, mouse wheel via `Input.MouseScrollY`, etc.). Game View feeds mouse position in **framebuffer pixels** (DIP × render scale) so UI hit-tests align on HiDPI displays
7. Physics simulation runs (CharacterController, collision detection)
8. Audio sources begin playback (if `PlayOnAwake` is set)
9. Particle emitters begin emitting
10. Animators play their default state

**When you press Stop:**
1. All Behaviors receive `OnDisable()` then `OnDestroy()`
2. All audio playback is stopped
3. The scene is deserialized from the snapshot, restoring the exact pre-play state
4. Material textures are restored
5. Terrain data is reloaded from per-tile terrain asset files (`.terrain.json` or `.terrain.bin` per `TerrainAssetPath`)
6. Running coroutines and `Invoke` timers are cleared
7. **Undo history is preserved:** edits you made before pressing Play stay on the Undo/Redo stacks. The pre-Play history is set aside when Play starts (edits made during Play have their own temporary history) and restored on Stop, with references re-pointed at the objects recreated from the snapshot (matched by hierarchy position and name). Objects whose names or order changed in ways the matcher cannot pair keep pointing at the old instances, so undoing those entries has no visible effect.

**Pause / resume** keeps clocks (`Time.time`, `Time.timeScale`) and running coroutines; only a fresh Play (from Stop) resets them.

The Game View also displays an FPS counter next to the stop button. When script sampling is enabled, the HUD overlay can show GL frame ms, planet chunk/triangle counts, and top script costs for quick play-mode profiling.

### Input During Play Mode
During play mode, the Game View captures input and feeds it to the `Input` system:
- Keyboard state (held/down/up transitions per frame)
- Mouse position, delta, and button state
- Axis smoothing is applied (Sensitivity/Gravity parameters)
- Action bindings are evaluated (Jump, Sprint, Fire1, etc.)

---

## Hierarchy Panel

Shows the scene as a tree of GameObjects with expand/collapse nodes for the parent-child hierarchy. When a scene has no objects, a centered empty-state hint prompts you to right-click or press **+** to create one.

### Header toolbar & search strip

At the top of the panel, a compact toolbar provides quick actions without duplicating the dock tab title:

| Control | Purpose |
|---------|---------|
| **Create (`+`)** | Opens the Create menu (**Empty Child**, **Cube**, **Cone**, **Cylinder**, **Import Model**) targeting the current selection (or scene root if nothing is selected). |
| **Expand All / Collapse All** | Expand or collapse the full hierarchy tree in one click. |
| **Filter toggle (funnel icon)** | **Hide or show** the search strip. When hidden, filters are not applied and the tree stays visible; a dot indicator appears on the funnel icon when collapsed. |
| **Search objects (`Ctrl+F`)** | Rounded search pill with a leading search icon, substring match on `GameObject.Name` (case-insensitive), a clear (`×`) button (`Escape` also clears), and an inline **component filter** toggle (`</>`) that reveals the optional **Component type contains** field (matches any behavior whose CLR type name contains the substring, e.g. `Mesh`, `Camera`). |
| **Match dropdown** | When either filter has text, a floating dropdown panel appears over the top of the tree showing matching objects as **hierarchy paths** (`Parent/Child/Target`). Selecting a row selects that object and requests a Scene View frame. |

Clear the search field (via `×` or `Escape`) to dismiss the match dropdown.

### Visual Indicators
Each row displays a **type icon** based on attached components (Camera, Light, Terrain/Planet, Mesh, UI, Particles, Audio, or empty node) alongside the object name.

| Indicator | Meaning |
|-----------|---------|
| **Default (theme)** | Normal active GameObject |
| **Blue (`#5599FF`) + `P` badge** | Prefab instance (has a `PrefabId`) |
| **Red (`#DD4444`)** | Disabled GameObject — either its own `Enabled` is `false`, or an ancestor is disabled. The entire subtree under a disabled object appears in red. |
| **Accent highlight on drag** | Highlights the target row (or tree border for root) when dragging a GameObject to reparent, or when dropping a **`.prefab`** or **model file** onto a parent object. |

### Actions
| Action | Input | Description |
|--------|-------|-------------|
| **Select** | Click | Select the object (shown in Inspector, highlighted in Scene View) |
| **Auto-frame in Scene View** | Click in Hierarchy | Focuses Scene View on the selected object |
| **Context menu** | Right-click | Grouped **Create** and **Prefab** submenus, object actions, expand/collapse, and **Reveal in Project** |
| **Reveal in Project** | Hierarchy context menu (`Ctrl+Shift+R`) or command palette | Selects the corresponding asset in the Project panel when the selection maps to a project file (e.g. model or prefab path) |
| **Reparent** | Drag and drop | Move objects in the hierarchy (updates parent-child relationships) with drop-target highlighting |
| **Import model / prefab** | Drag from Project (or OS) onto a row or empty tree | **Model** — import under the drop target (scene root if dropped on empty space). **`.prefab`** — instantiate as a child of the target (scene root when dropped on empty space) |
| **Expand/Collapse** | Arrow click | Navigate nested GameObjects |
| **Expand all / Collapse all** | Toolbar buttons or context menu | Expand or collapse the hierarchy tree in one action |
| **Keyboard shortcuts** | `Delete`, `Ctrl+D`, `F2`, `Ctrl+F`, `Ctrl+Shift+R`, `Ctrl+Z` / `Ctrl+Y` | Delete, duplicate, rename selected object; **Ctrl+F** expands and focuses the search bar; **Ctrl+Shift+R** reveals in Project; **Ctrl+Z** / **Ctrl+Y** (**Ctrl+Shift+Z**) undo/redo create, delete, duplicate, reparent, unparent, prefab instantiate, and rename actions (grouped atomically for multi-select) |

For multi-select from the Hierarchy, Scene View focuses the first selected object.

### Unsaved Scene Prompt
Opening/creating/closing projects now checks for unsaved scene changes and prompts with:
- **Save**
- **Don’t Save**
- **Cancel**

### Context Menu
| Option | Description |
|--------|-------------|
| **Create ▸** | **Empty Child**, **Cube**, **Cone**, **Cylinder**, and **Import Model** (FBX, OBJ, glTF, GLB, DAE) |
| **Prefab ▸** | **Create Prefab**, **Instantiate Prefab**, **Apply to Prefab**, **Revert to Prefab**, and **Unpack Prefab** |
| **Unparent** | Move the object to the scene root |
| **Duplicate (`Ctrl+D`)** | Clone the selected object |
| **Rename (`F2`)** | Rename the selected object |
| **Delete (`Delete`)** | Remove the selected object from the scene |
| **Expand All / Collapse All** | Expand or collapse the selected subtree (or full tree when clicked on empty space) |
| **Reveal in Project (`Ctrl+Shift+R`)** | Jump to the Project panel entry for the selected object’s asset, when resolvable |

### Default Scene
When a new project is opened with no existing scene, a default scene is created with:
| Object | Components |
|--------|------------|
| **Skybox** | Skybox (gradient sky, ambient 0.9) |
| **Main Camera** | Camera (perspective, FOV 60, near 0.1, far 1000) |
| **Directional Light** | Light (directional, white, intensity 1.0, shadows on) |
| **Cube** | MeshFilter (cube mesh) + MeshRenderer (default material) |

---

## Inspector Panel

Displays and edits properties of the selected GameObject. Supports single and multi-selection. The panel is a thin **shell** (`InspectorPanel.axaml` + code-behind) that builds UI on demand; heavy helpers live under `Views/Inspector/` (see **Architecture** below).

### Asset inspector mode
When `ProjectService.SelectAssetForInspector` runs (Project **single-click** on supported assets, **Quick open**, or programmatic selection), the Inspector switches to **asset** mode instead of the scene selection. Scene selection is remembered while asset mode is active; clearing asset selection or picking a Hierarchy/Scene object returns to the saved GameObject inspector unless **Lock** is on.

| Asset type | Inspector content |
|------------|-------------------|
| **`.material` / `.mat`** | Full material editor (shader path, tint, PBR sliders, texture slots, dynamic shader properties) |
| **Image** (PNG, JPG, TGA, BMP, TIFF, GIF, WebP, DDS, **PSD**, **PSB**, …) | **Texture Asset** — path, decoded preview (PSD/PSB via Magick / `Texture2D.FromFile`), dimensions and file size, **Reveal in Explorer** |
| **Model** (FBX, OBJ, glTF, GLB, DAE, …) | **Model Asset** — CPU mesh preview, mesh stats, **Import into Scene**, **Reveal in Explorer** |
| **`.prefab`** | **Prefab Asset** — name, id, serialized summary, **Instantiate in Scene**, **Reveal in Explorer** |

Dedicated graph and clip editors (shader, biome graph, blueprint, bone animation) open in their own dock tabs on **double-click** / **Open**, not in this asset view.

### Lock & Header
The compact header bar shows the active selection summary (object name, multi-selection count, material or asset file name, or **No selection**) alongside a rounded **Lock** pill toggle. While **Locked**, selection changes do not rebuild the panel until you unlock it.

### Layout (single selection)
1. **Name** — enabled checkbox + editable name
2. **Object** — foldable Tag / Layer section
3. **Transform** — foldable Position / Rotation / Scale with color-coded **X / Y / Z** axis badges (always the mandatory `GameObject.Transform`, not duplicated in the component list)
4. **Components** — one rounded card per `Behavior` in `GameObject.Behaviors`
5. **Add Component bar** — Paste, Quick Add, and accent-styled **+ Add Component** at the **bottom**

### Multi-object editing
Select several objects (Ctrl/Shift-click in the Hierarchy). The Inspector shows one shared view:
- **Object** — Enabled, Name, Tag, Layer.
- **Transform** — Position / Rotation / Scale, with each X/Y/Z axis checked separately.
- **Components** — only components present on every selected object, with their simple persisted fields (numbers, text, booleans, enums, vectors, colors). A note counts components missing from some objects.

Values that differ show **—** (or an empty checkbox). Editing a field sets it on every selected object as **one undo step**. Lists, meshes and materials show "Multi-edit not supported". **Show each separately** switches to the stacked per-object inspectors; **Edit shared values** switches back. The view refreshes after undo and gizmo moves.

### Folds
**Object**, **Transform**, and each component header use a **▾ / ▸** chevron. Click the chevron to collapse or expand that section. Fold state is remembered per GameObject while it stays in memory (same selection session). Component headers still expose **Enabled**, **Copy**, and **Remove** when collapsed.

### Header
- **Enabled checkbox** — toggle next to the name field. Unchecking disables the entire GameObject and all its children: they are hidden from the scene, skipped during Update/FixedUpdate/LateUpdate, excluded from scene queries (`SceneQuery.FindBehaviors`), and shown in red in the Hierarchy. This does not change the individual component `Enabled` flags — it overrides them at the GameObject level.
- **GameObject name** — editable text field

### Object (Tag & Layer)
Below **Name**, the foldable **Object** section edits:
- **Tag** — string label (default `Untagged`), saved with the scene. Used by **`TriggerVolume`** filters, gameplay queries, and scripting.
- **Layer** — named picker for layers **0–31**, saved with the scene. Used with **`TriggerVolume.LayerMask`**, raycast masks, **`Rigidbody`/`CharacterController.CollisionLayerMask`**, and the project **collision matrix** (**Settings → Physics Layers…** / `PhysicsLayers`).

### Components
Each component (Behavior) on the selected object shows:
- **Enable checkbox** — toggle the component on/off
- **Component name** — type label (e.g., "MeshRenderer", "PlayerMovement")
- **Copy** — serializes the component with the same rules as scene save; use **Paste component** (bottom bar) to add a duplicate instance on this or another GameObject. Transform is not copyable.
- **Remove button** — delete the component (Transform cannot be removed)
- **Properties** — default rows from public read/write properties, minus `[HideInInspector]`, plus type-specific editors (see **Property editors** and **Inspector attributes** in the Scripting doc)

Built-in components can register extra chrome via `ComponentInspectorRegistry` (terrain tools, trigger reactions, dialogue summary, etc.) without editing the main panel.

### Rebuild policy
The inspector avoids full tree rebuilds when nothing structural changed:

| Event | Rebuild? |
|-------|----------|
| New selection / multi-select change | Yes |
| Lock unlock (sync to current selection) | Yes |
| Add / remove / paste component | Yes (scroll offset preserved) |
| Typing in a field, sliders, gizmo drag | No — controls update in place |
| Undo / redo | Property edits update in place via `PropertyChangeCmd` (`Name`, `Enabled`, `Tag`, `Layer`, `Transform`, reflected properties); add/remove/paste component edits rebuild the component list while preserving scroll offset |

`SelectionService.Touch()` (used after undo and during gizmo drags) re-fires `Changed` but does **not** bump `SelectionService.Version`, so the inspector skips a full rebuild when the selection set is unchanged.

### Property editors
| Type | Editor | Notes |
|------|--------|-------|
| `string` | Text field | Single-line; path fields normalize to project-relative on commit |
| `string` + `[AssetPath]` | Import / Clear / drop zone | Shared `AssetPathEditor`; presets for audio, image, model, model-or-texture; accepts Project drags and OS file drops |
| `string` `*Path` / `*File` / `*Asset` (no attribute) | Inferred `AssetPathEditor` when the name matches | e.g. `AlbedoPath`, `BlueprintPath`, `ShaderPath`, `BiomeGraphPath` — same Import / drop behavior as `[AssetPath]` |
| `int` / `float` / etc. | Text field or slider | `[Range(min,max)]` → slider + numeric box with undo on drag |
| `bool` | Checkbox | |
| `Vector3` (`Core.Vector3`) | Three bound fields (X, Y, Z) | Binds through `Transform.Position.X` style paths for gizmo/undo |
| `System.Numerics.Vector3` | RGB swatch + R/G/B fields | Swatch opens the same color flyout as `Color` |
| `Color` | Swatch + hex/name field | Swatch opens RGBA slider flyout |
| `enum` | Dropdown | |
| `GameObject` | Scene combo + drop zone | Pick from hierarchy list; drop a **Hierarchy** row or **`.prefab`** (instantiates on drop) |
| `Behavior` / `T : Behavior` | Filtered combo + drop zone | Lists scene objects that already have `T`; drop a GameObject that carries the component |
| `Mesh` | Primitive combo + model drop | Built-in primitives or drop a **model file** from Project to assign imported mesh |
| `Texture2D` / texture slots (material UI) | Preview + drop zone | Drop image files from Project onto material texture rows |
| `List<>` | Expandable list | Add/remove/reorder; sub-editors for complex elements (including nested `GameObject` / `Behavior` refs) |

### Inspector attributes (scripting)
On properties and fields:

| Attribute | Effect |
|-----------|--------|
| `[HideInInspector]` | Excluded from the default property list (use custom UI or another property) |
| `[Range(min, max)]` | Slider + text box for numeric types |
| `[AssetPath(...)]` | Import dialog + Project/OS drag-drop; `AssetPathKind.Audio`, `.Image`, `.ModelOrImage`, or custom extensions (includes **PSD** / **PSB** on image presets) |

See [06 — Scripting & Extensibility](06_Scripting_And_Extensibility.md#inspector-attributes-and-custom-inspectors).

### Adding components
At the **bottom** of the inspector:

| Control | Action |
|---------|--------|
| **Paste component** | Instantiates the last copied component on this GameObject |
| **Quick Add...** | Searchable picker across all categories and scripts |
| **+ Add Component** | Hierarchical category menu (cached catalog; see below) |

Click **"+ Add Component"** to open a hierarchical popup menu. Components are organized into category submenus, similar to Unity's component picker:

| Category | Components |
|----------|-----------|
| **2D** | Camera2D, SpriteRenderer, SpriteAnimator, Tilemap, BoxCollider2D, Rigidbody2D |
| **AI** | BehaviorTreeRunner |
| **Animation** | Animator, IKConstraint |
| **Audio** | AudioListener, AudioSource, ReverbZone |
| **Dialogue** | DialogueRunner |
| **Effects** | Decal, ParticleEmitter, PostProcessVolume |
| **Environment** | Skybox, Terrain, TerrainStreamer, Tree, TreeLOD, VegetationPainter, Water, Asteroid, AsteroidField |
| **Misc** | Any components without a category annotation |
| **Navigation** | NavMeshAgent, NavMeshObstacle, OffMeshLink |
| **Networking** | NetworkAnimator, NetworkIdentity, NetworkTransform, NetworkSyncVars — hosting uses static `Game_Engine.Core.Networking.NetworkManager` (or Standard Assets `ServerHostController` / `NetworkJoinFlow`). Helpers `NetworkGameplayRules`, `NetworkWorldDiagnostics`, `LanDiscovery`, `NetworkLagCompensation` live in the same namespace but are code-only (see [09 — Scene & Project](09_Scene_And_Project_Management.md#networking)). |
| **Physics** | BoxCollider, CapsuleCollider, CharacterController, MeshCollider, PlayerMovement, Rigidbody, RigidbodyPlayer, TriggerVolume |
| **Rendering** | Camera, Light, MeshFilter, MeshRenderer, MeshLodGroup, ReflectionProbe, SkinnedMeshRenderer |
| **Timeline** | TimelinePlayer |
| **UI** | Canvas, RectTransform, UIButton, UIDropdown, UIElement, UIImage, UIInputField, UILayoutGroup, UIPanel, UIProgressBar, UIScrollView, UISlider, UIText, UIToggle |
| **Scripts** | Any custom Behavior scripts compiled from `Assets/` or `Packages/` |

Each category expands into a submenu listing its components alphabetically. The **Scripts** submenu appears below a separator at the bottom. Scripts that are present in source but not yet compiled show a "(source only)" label.

Components are assigned to categories using the `[ComponentCategory("Name")]` attribute on their class declaration.

**Component catalog:** Built-in types and project scripts are cached in `ComponentCatalog` (invalidated on project open/close and script recompile). Full inspector rebuilds do not rescan every assembly.

For faster keyboard-first insertion, use **Quick Add...** in the bottom bar and type to filter component names across categories and scripts.

### Runtime UI components
`UIElement` and derived UI behaviors show grouped Inspector sections: **UI (common)** (raycast, color, opacity sliders, focusable flag, optional opacity target easing), plus type-specific blocks for **Button**, **Slider**, **Toggle**, **Input field**, and **Progress bar** (with a **Value** slider tied to min/max). Runtime-only pointer flags are hidden from the default property list.

### Terrain Inspector
When a Terrain is selected, the Inspector shows specialized sections:
1. **Terrain Tools** — toolbar of 10 brush tools for sculpting and painting
2. **Brush Settings** — Radius, Strength, and Falloff sliders
3. **Terrain Layers** — multi-material layer management (up to 8 layers) with texture selection and tiling sliders
4. **Tree Painting Settings** — density, scale range, rotation, and a tree asset list for switching between procedural and imported tree models

### Planet Terrain Inspector
When a `PlanetTerrain` is selected, the Inspector includes **Planet brushes (Scene View)** above the usual component properties: tool toggles (**Dig**, **Build**, **Smooth**, **Flatten**) and **Radius** / **Strength** / **Falloff** sliders. Scene View uses those settings for sculpting (height + crust occupancy — see [Planet System](13_Planet_System.md#dig-edits-and-planetvox)). Play-mode digging via **PlanetTool** uses a separate routed path (pit / terrace / tunnel). Scroll the component for **water surface** tuning (Gerstner scale/speed, ripples, foam, reflectivity) and **underwater post** fields (`Customize Underwater` overrides biome tint/fog/caustics; god rays, particles, absorption, vignette, and chromatic always apply). Default planet **Radius** is 1000; worlds can go to 10× that size (10000), with layout noise capped so continents and ranges stay planet-scale.

### Asteroids
Add **Asteroid** for one rock, or **AsteroidField** for a cluster. A new field starts with **Count** 48, **Min Radius** 0.35, and **Max Radius** 16, so the cluster mixes small rocks with a few large ones. Raise **Count** for a denser belt. Set **Base Texture**, then add entries to **Ores**. Each ore has an id, a texture, how many units it holds, and how much of the surface it covers. The editor paints those ore textures onto the base. Field rocks are spawned at runtime and are not saved with the scene. A field already in the scene keeps the Count and radius values it was saved with. After the rocks are showing, changing Count, radius, seed, texture, or ores waits 15 seconds from the last edit before the field rebuilds, so typing a value does not remesh on every digit. Game scripts mine a rock with `TryMine`, `TryMineWorld`, or `Mine` and read the ore id and amount from the result. See [03 — Asteroid](03_Components_Reference.md#planetlifestreaming--planetfloraspawner--planetscatterrenderer--planetfaunatablebehavior--planetveindeposit--asteroid--asteroidfield).

### Custom Inspectors
Components can implement `ICustomInspector` to provide custom Avalonia UI in the Inspector panel, or use `[CustomInspector(typeof(TargetComponent))]` on a separate class.

Several built-in components have dedicated custom inspectors:

| Component | Inspector Features |
|-----------|-------------------|
| **PlanetVegetationSystem** | Planet Vegetation runtime controls — live `Leaf Groups` / `Instances` stats, `Full Biome Populate` mode toggle, and one-click `Spawn Vegetation (Scene View)` / `Respawn (Clear + Spawn)` actions |
| **PlanetPlayerSpawner** | Gameplay — one-click play-mode player spawn on the crust (`RigidbodyPlayer` + capsule + camera + optional post-process) |
| **ReflectionProbe** | **GpuCubemap** — explains runtime GPU cubemap allocation (not an importable 2D texture); **Request recapture** sets `NeedsCapture` |
| **TriggerVolume** | **On enter** / **On exit** reaction rows (`LoadScene`, `SetObjectEnabled`, `PublishChannel`) with parallel list persistence |
| **DialogueRunner** | Compact summary (name, mode, voice volume, auto-advance, node count) + **Open Dialogue Editor** — full node/variable editor in a separate window (`DialogueEditorWindow`) |
| **BehaviorTreeRunner** | Behavior tree editor — hierarchical node view with type selectors, child management, blackboard key-value editor, tick interval and running state |
| **TimelinePlayer** | Timeline asset editor — name/duration/loop, playback status, track list with type badges and mute toggles, per-clip start/duration/blend/speed editors, track-type-specific fields |

### Dialogue Editor window
Opened from **DialogueRunner → Open Dialogue Editor**. Hosts the full dialogue tree UI (nodes, choices, variables, voice paths) that previously lived inline in the inspector. The window clamps to the monitor work area, includes a bottom **Close** button, and closes on **Escape**.

### Inspector architecture (`Views/Inspector/`)
| File | Role |
|------|------|
| `InspectorContext.cs` | Public `ICustomInspector`, `[CustomInspector]`, `InspectorContext` API for user scripts |
| `AssetPathEditor.cs` | Shared Import / Clear / drop-zone for `[AssetPath]` and inferred `*Path` string properties |
| `ObjectReferenceEditor.cs` | `GameObject`, `Behavior`, mesh, material, and texture reference fields; Project drag formats |
| `EditorModelDrop.cs` | Model / prefab paths from Project; Scene and Hierarchy import drops |
| `ComponentCatalog.cs` | Cached built-in + script list for **Add Component** |
| `IComponentInspector.cs` / `ComponentInspectorRegistry.cs` | Per-component chrome and hidden-property hooks |
| `BuiltinComponentInspectors.cs` | Registrations for terrain, dialogue, BT, timeline, etc. |
| `IInspectorHost.cs` / `InspectorPanel.Host.cs` | Host surface for heavy builders still on the panel |
| `InspectorFold.cs` | Object / Transform / component fold state |

### List Property Editor
`List<T>` properties are rendered with a dedicated expandable editor that supports:
- **Add/Remove** items with +/- buttons
- **Reorder** items with up/down arrows
- **Sub-inspectors** for complex element types (nested property editors for non-primitive types)
- Adapts automatically to the element type (`string`, `int`, `float`, custom objects, etc.)

---

## Project Panel

File browser for the project directory with asset management capabilities.

- **Lazy tree:** On project open, only the top-level **Assets**, **Scenes**, **Packages**, and **Builds** entries load **one folder level** deep. Expanding a folder loads its immediate children on demand instead of walking the whole disk up front (keeps large projects responsive at open).

- **Header**: Displays a folder glyph, the project name in bold, and the project root path in a dimmed, ellipsis-truncated line with a full-path tooltip.
- **Toolbar**: Compact **Refresh** button (icon + label), **Empty Scene** (writes a new empty `.scene` in the current folder), and **+** button (`Create or Import` flyout with **Create** → Folder, C# Script, Scene, Material, and **Import Files…**).
- **Typed icons & dimmed extensions**: Tree rows show vector icons by asset type (folder, scene, prefab, script, material, texture/image, model/mesh, audio, generic file) with dimmed file extensions and a drop-target highlight when dragging files or folders onto a folder row.
- **Empty state**: Displays a centered hint when no project is open, no assets exist yet, or a filter matches nothing.

For keyboard-driven access to many of the same file types from anywhere in the editor, use **Quick open** (**Ctrl+O**) on the main window (see **Global shortcuts** under Editor Layout).

### Selecting vs opening assets
| Input | Behavior |
|-------|----------|
| **Single-click** | **Materials**, **prefabs**, **models**, and **images** (including PSD/PSB) call `SelectAssetForInspector` — preview and asset actions appear in the Inspector without opening a separate editor tab. |
| **Double-click** or context **Open** | Runs `TryOpenProjectFileAsync`: `.cs` → Script Editor; `.scene` → load scene (with unsaved prompt); materials / models / textures / prefabs → Inspector; `.shader` / `.shadergraph` → Shader Editor; `.biomegraph` → Biome Graph; `.blueprint` → Blueprint; `.boneanim` → Animation panel; other files may open in the OS default app. |
| **Drag** from a file row | Starts a drag with `ProjectNodePath` so Inspector fields and Scene/Hierarchy can accept the file. |

### Search filter
- The rounded **Filter** search pill above the tree narrows entries by **file or folder name** (case-insensitive substring) and includes a clear (**×**) button when text is entered. Empty filter shows the full **Assets**, **Scenes**, **Packages**, and **Builds** roots.
- **Ctrl+F** while the Project panel (or its children) has focus focuses the filter and selects its text.

### Folder Structure
```
ProjectRoot/
├── Assets/              # Game assets
│   ├── Models/          # 3D models (FBX, OBJ, glTF)
│   ├── Textures/        # Image files (PNG, JPG, BMP, TGA, PSD, …)
│   ├── Materials/       # Material definitions (.material)
│   ├── Scripts/         # C# scripts (.cs)
│   └── Terrain/         # Terrain data (`.terrain.json` and optional `.terrain.bin`)
├── Scenes/              # Scene files (.scene)
├── Packages/            # Editor extensions and reusable scripts
├── Builds/              # Compiled script assemblies (auto-generated)
│   └── EditorScripts_<timestamp>.dll
└── Temp/                # Temporary working files
```

### File Actions
| Action | How | Description |
|--------|-----|-------------|
| **Preview asset** | Single-click `.material`, `.prefab`, model, or image | Inspector **asset** mode (see **Asset inspector mode**) |
| **Open** | Double-click, or right-click **Open** | Shared project file dispatcher (editors + Inspector per table in **Selecting vs opening**) |
| **Open script** | Double-click / Open `.cs` | Built-in Script Editor |
| **Load scene** | Double-click / Open `.scene` | Loads the scene (unsaved-scene prompt when needed) |
| **Shader / graph / clip** | Double-click / Open `.shader`, `.shadergraph`, `.biomegraph`, `.blueprint`, `.boneanim` | Focuses or creates the matching dock tab and loads the file |
| **Create script** | **+** flyout > New C# Script | Creates a new C# file with Behavior template |
| **Create scene** | **Empty Scene** toolbar button, or **+** > New Scene | Creates a new empty `.scene` file |
| **Create material** | **+** flyout > New Material | Creates a new `.material` file |
| **Create folder** | **+** flyout > New Folder | Creates a subdirectory |
| **Import files** | **+** flyout > Import Files… | Opens file dialog for external assets |
| **Load additive scene** | Right-click `.scene` > **Load Additive** | Appends that scene's roots; Hierarchy suffixes names with `[SceneName]` |
| **Unload additive scene** | Right-click `.scene` > **Unload Additive** | Destroys roots loaded from that additive scene |
| **Reveal in Explorer** | Right-click > Reveal in Explorer | Opens the folder in the OS file manager |
| **Rename / Duplicate / Delete** | Right-click, or **F2** / **Ctrl+D** / **Delete** (panel focus) | Duplicate and Delete work on the whole multi-selection (**Ctrl/Shift+click**); Delete asks once and moves the files to the Recycle Bin |
| **Open / expand** | **Enter** (panel focus) | Opens the selected file or toggles the selected folder |
| **Refresh** | Right-click > Refresh | Reloads the file tree; expanded folders and the selection are kept |
| **Auto refresh** | Automatic (toggle in **Edit → Preferences**) | Files changed outside the editor refresh the tree, re-import changed textures (materials using them reload) and recompile changed scripts (when not playing) |
| **Quick open** | **Ctrl+O** (main window) | Same open dispatcher as double-click (see **Global shortcuts**) |
| **Focus filter** | **Ctrl+F** (panel focus) | Focuses the project filter field |
| **Move** | Drag a file or folder onto another folder | Moves it and rewrites references (see below) |
| **Create data asset** | **+** > Create > New Data Asset… | Pick a `DataAsset` type (including compiled scripts); edit it in the Inspector |
| **Create string table** | **+** > Create > New Localization Table | Creates a `*.strings.csv`; select it to edit keys/languages and the project default language |

### Rename-safe asset references
Renaming or moving a file or folder in the Project panel rewrites every saved path to it in project text files (scenes, prefabs, materials, `.asset` and other JSON files — forward-slash, backslash, absolute and Assets-relative forms), in objects of the open scene, and the current scene path if the scene itself moved. Similar names (`Textures/A2`, `TexturesOld/…`, `A.png.bak`) are left alone. `.import.json` and `.meta` sidecars move with the asset and are hidden from the listing. Each rename/move is **one undo step** (undo moves it back and rewrites again).

Files moved **outside** the editor are detected on **Refresh** and on a **deferred** scan after project open: once the hierarchy has painted, `AssetDatabase` fingerprints `Assets/` and `Scenes/` on a background thread and posts reference rewrites to the UI thread. The toolbar **Refresh** runs the same matching immediately. External folder moves are tracked file by file. **Duplicate** (**Ctrl+D**) and **Delete** carry sidecars (`.import.json`, `.meta`) with the asset; Delete sends files to the Windows **Recycle Bin** after a confirmation.

---

## Console Panel

Displays log messages from the engine, scripts, and extensions.

### Toolbar, search, and severity filters
- Use the compact icon-and-label toolbar (**Clear**, **Copy Selected**, and the accent-highlighted **Auto-scroll** toggle) for quick log triage.
- Use the rounded **search** pill (with inline clear button) to filter visible lines by substring, combined with the severity toggles.
- Toggle the color-coded **Info / Warn / Error / OK / Debug** chips to show or hide severities.
- Log entries are displayed in a framed, theme-aware list with dimmed timestamps, pill severity badges, subtle row separators, and high-contrast message text in both Light and Dark themes.
- **Ctrl+L** (while the Console panel or its children have focus) clears the log output, same as **Clear**.
- Each severity chip shows its message count. History is shared by every Console tab (last 2000 messages), so a tab opened later still shows earlier logs.
- **Collapse** merges identical messages into one row with a count badge. **Error Pause** pauses Play when an error is logged. Both toggles are remembered (also in **Edit → Preferences**).

### Details, stack traces and context objects
- Selecting a row opens a details pane with the full message, the context object and the stack trace (warnings, errors and exceptions). **Copy Selected** includes the stack trace.
- Scripts can pass a context object: `Log.Warning("Missing target", gameObject)`. **Double-clicking** such a row selects and frames that object in the Scene View.

### Open log location in Script Editor
- **Double-click** a line that contains a C# path in compiler style (e.g. `C:\path\File.cs(12,5)` or `in File.cs:12`), in the message or its stack trace, to open the **Script Editor** at that line (file must exist on disk).

### Message Types
| Icon/Color | Level     | Source                           |
|------------|-----------|----------------------------------|
| Blue       | Info      | General information messages     |
| Yellow     | Warning   | Non-critical issues and alerts   |
| Red        | Error     | Errors, exceptions, compilation failures |
| Green      | Success   | Completed operations             |
| Gray       | Debug     | Debug output from LogLifecycle   |

### Commands
Type in the input field at the bottom of the Console and press Enter:
| Command | Description |
|---------|-------------|
| `help` | List all available commands |
| `clear` | Clear the console output |
| `log <message>` | Output an info message |

### Script Logging
Scripts can write to the Console from any Behavior:
```csharp
LogInfo("General information");
LogWarning("Something to watch");
LogError("Something broke");
LogSuccess("Task completed");
LogDebug("Debug details");
```

Or use the global `Log` class from any code:
```csharp
Log.Info("Global log message");
Log.Warning("Global warning");
Log.Error("Global error");
```

---

## Script Editor

Built-in C# script editor integrated into the editor (default window about **1280×800**; size, position, maximized state, and **script tree** column width are restored from `%AppData%/GameEngine/editor_settings.json` when you reopen the Script Editor).

### Menu bar
- **File** — **New C# Script…** (toolbar **New** or **Ctrl+N**), Save, Save As, Reload, Close Tab, **Recent Scripts**, Exit
- **Edit** — Undo, Redo, Cut, Copy, Paste, Select All, Find, Replace, Go to Line…, Format Document (same behavior as keyboard shortcuts below)
- **View** — toggles for minimap, line numbers, and word wrap (same as toolbar; ✓ in the menu shows the current state)
- **Build** — Build All (**Ctrl+Shift+B**)

### New scripts
- **File → New C# Script…** or **Ctrl+N** creates a `.cs` file with a minimal `Behavior` subclass template under the **selected folder** in the left script tree if that selection is a folder (or the folder containing a selected file); otherwise under the first indexed **Scripts** root (usually `Assets/Scripts`), creating that folder if needed.
- Right-click the script **tree** — **New C# Script…** or **Open containing folder** (OS file explorer).

### Editing shortcuts (when the code editor has focus)

| Shortcut | Action |
|----------|--------|
| **Ctrl+Z** / **Ctrl+Y** | Undo / Redo |
| **Ctrl+X** / **Ctrl+C** / **Ctrl+V** | Cut / Copy / Paste |
| **Ctrl+A** | Select all |
| **Ctrl+F** / **Ctrl+H** | Find / Replace |
| **Ctrl+G** | Go to line |
| **Ctrl+D** | Duplicate line |
| **Ctrl+/** | Toggle line comment |
| **Ctrl+L** | Select line |
| **Ctrl+Shift+K** | Delete line |
| **F12** / **Shift+Click** | Go to definition |
| **Shift+F12** | Find references |
| **Ctrl+Shift+R** | Rename symbol |
| **Ctrl+Shift+O** | Definition Files list |
| **F8** / **Shift+F8** | Next / previous diagnostic |
| **Ctrl+Tab** / **Ctrl+Shift+Tab** | Next / previous tab |
| **Ctrl+W** | Close current tab |
| **Ctrl++** / **Ctrl+−** / **Ctrl+0** | Font size up / down / reset |

### Other features
- **Syntax highlighting** for C# keywords, types, strings, and comments
- **Format** (toolbar or **Edit → Format Document**) — Roslyn **Format Document** on the current buffer
- **Diagnostics strip** — below the editor, live Roslyn diagnostic counts and the first error/warning message when present
- **Code folding** — fold/unfold supported blocks from gutter fold controls
- **Minimap** / **Line numbers** / **Wrap** — toolbar or **View** menu; same persisted flags as **Settings** → script editor toggles (`editor_settings.json`)
- **Compile** — **Build All** compiles all `.cs` files from `Assets/` and `Packages/` (same pipeline as **Scripts: Compile and Reload Extensions** in the **command palette**, **Ctrl+Shift+A**). Scripts also auto-compile on **project open** and before **Play** when sources are newer than the last `EditorScripts_*.dll` — you do not need to open the Script Editor first.
- **Quick open** (**Ctrl+O**) on the main window — jump to a `.cs` file under the project without browsing the Project panel
- **Hot-reload** — recompiles and loads the new assembly into a collectible `AssemblyLoadContext` without restarting the editor
- **Error display** — compilation errors appear in the Console panel with file path, line number, and error message (double-click to open here)
- **Multi-file** — all scripts are compiled together into a single DLL (`Builds/EditorScripts_<timestamp>.dll`)

### Compilation Process
1. All `.cs` files from `Assets/` and `Packages/` are collected
2. Roslyn compiles them into a DLL with references to the engine assembly
3. The assembly is loaded into a collectible `AssemblyLoadContext`
4. New `Behavior` types become available in the "Add Component" dropdown
5. New `EditorExtension` types are discovered and their menus are built
6. Old assemblies are unloaded (previous `AssemblyLoadContext` is collected)

---

## Animation Panel

The Animation panel provides a timeline-based editor for bone animations and a state machine graph for the `Animator` component.

### Animation Clip Editor
- **Animation clip selection** — choose which clip to edit (property clips or `[Bone] Idle`, `[Bone] Walk`, etc.)
- **Keyframe editing** — add, move, and delete keyframes on the timeline
- **Timeline scrubbing** — drag the playhead to preview animation at any point
- **Bone visualization** — see which bones are affected by each keyframe
- **Transport controls** — Play / Pause / Stop preview the selected clip on the **Scene View** character without entering Play mode

Bone animations are imported automatically from 3D model files (FBX, DAE; see [10 — Model Import](10_Model_Import_And_Assets.md)) and stored as `.boneanim` files next to the model in a `{ModelName}_Animations/` folder. **Double-click** or **Quick open** a `.boneanim` file to load it in the Animation panel tab.

### Editor Preview (No Play Mode Required)
Skinned characters animate in **Scene View** when you preview from the Animation panel:

1. Select a GameObject with an `Animator` and `SkinnedMeshRenderer` (e.g. **StarterCharacter**).
2. Open the **Animation** tab.
3. Pick a clip from the dropdown (`[Bone] Walk`, etc.) **or** click a state node in the **State Machine** view.
4. Press **Play** on the transport bar — the Scene View updates each frame.

The Game View stays dark while stopped; use Scene View for editor animation preview. During **Play** mode, the Animation panel does not override the runtime `Animator` (live gameplay drives poses instead).

### Animator State Machine
When a GameObject with an `Animator` component is selected, the Animation panel displays an interactive state machine graph:
- **States** — rectangular nodes positioned on a canvas, draggable for layout
- **Transitions** — directed arrows between states, shown as lines with arrowheads
- **Add State** — right-click the canvas or use the "Add State" button to create new animation states with a clip reference
- **Add Transition** — click a state, then click another state to create a transition between them
- **Delete** — select a state or transition and press Delete to remove it
- **Selection** — click states or transitions to select them (highlighted with a distinct color); **clicking a state** switches the active clip and previews it in Scene View
- **Inspector integration** — selected states show their clip assignment and transition conditions in the Inspector

States and transitions are stored on the `Animator` as `StateList` / `TransitionList` and **persist in `.scene` files** and across **Play → Stop** snapshot restore. Save the scene after editing the state machine so clip paths are written to disk.

The State Machine view shows condition summaries on transitions, blend-tree badges, the default state (orange) and an **Any State** node; right-click a state → **Set as Default**. The **Add Transition** dialog creates typed conditions and has an exit-time checkbox. Add/delete in the view are undoable (dragging node positions is not). The view shows the base layer only; other layers are edited in the Inspector.

### Animator Controller (Inspector)
Select an object with an `Animator`. The **Animator Controller** section below the regular fields edits:
- **Parameters** — **+ Float / Int / Bool / Trigger** with defaults.
- **States** — **+ State** (clip) or **+ Blend Tree** (type, parameter(s), **+ Motion** with threshold or 2D position).
- **Transitions** — From (or Any State) / To, duration, exit time, and **+ Condition** rows (all must pass).
- **Layers** — **+ Layer**, weight, Override/Additive, bone mask (comma-separated, optional children). **Editing layer** picks which layer's states and transitions are shown.
- **Root motion** — Apply Root Motion, Root Bone Name, Scale, Include Y.

All edits are undoable and saved with the scene.

### Animation Events
- The thin lane under the time ruler shows event markers. **Double-click** it (or press **+ Event** in the left list) to add an event; **drag** a marker to move it; **right-click** a marker to delete it.
- Edit time, method name and optional string/float/int arguments in the **Events** list.
- Event edits are undoable and saved into the clip file automatically; **Save** in the toolbar writes keyframes too. Clips without an asset file (embedded in a model) keep edits in memory and show "not saved".
- At runtime the event calls the named method on every enabled Behavior of the GameObject (see [03 — Animator](03_Components_Reference.md#animator)).

---

## Timeline / Cutscene Sequencer Panel

The Timeline Sequencer panel provides a visual editor for creating and editing cinematic sequences, cutscenes, and scripted events. Access via **Window > New Timeline Tab**.

### Overview
```
┌──────────────────────────────────────────────────────────┐
│  [▶ Play] [⏸ Pause] [⏹ Stop]  Loop ☐  Duration: 10.0  │
│  Speed: 1.0  Time: 0.00 / 10.00  Timeline: My Cutscene │
├─────────────────┬────────────────────────────────────────┤
│  Track List     │  Time Ruler + Clip Canvas              │
│  ┌───────────┐  │  0s    2s    4s    6s    8s   10s     │
│  │ Anim Track│  │  ██████████░░░░░░░░░░░░░░░░░░░        │
│  │ Audio     │  │  ░░░░░░░░░██████████████░░░░░░░░      │
│  │ Camera    │  │  ████░░░░░░░░░░░░░██████████████      │
│  │ Activation│  │  ██████████████████████████████        │
│  │ Event     │  │  ░░░░░░░█░░░░░░░░░░░░░░░░░░█░░       │
│  └───────────┘  │                    ▼ (playhead)        │
├─────────────────┴────────────────────────────────────────┤
│  [+ Add Track]                                           │
└──────────────────────────────────────────────────────────┘
```

### GameObject Binding
- Select a GameObject from the dropdown to bind the TimelinePlayer to it
- If the selected GameObject has no `TimelinePlayer` component, click **"Add Player"** to attach one
- Click **"New Timeline"** to create a fresh `TimelineAsset` on the bound player

### Playback Controls
| Control | Description |
|---------|-------------|
| **Play** | Start timeline playback from the current time |
| **Pause** | Pause playback |
| **Stop** | Stop and reset to time 0 |
| **Loop** | Toggle looping behavior |
| **Duration** | Set the total timeline duration (seconds) |
| **Speed** | Playback speed multiplier |
| **Time** | Current playback time (editable for seeking) |

### Track Types
| Type | Color Badge | Description |
|------|-------------|-------------|
| **Animation** | Blue | Plays bone animations on target GameObjects via their Animator component |
| **Camera** | Green | Enables/disables camera GameObjects to switch between viewpoints |
| **Audio** | Orange | Plays audio clips (`.wav`, `.mp3`, `.ogg`) at specified times |
| **Activation** | Purple | Enables/disables target GameObjects during clip time ranges |
| **Event** | Red | Fires named events via the EventBus at clip start times |

### Track Operations
- **Add Track** — click "+ Add Track" and select a track type from the context menu
- **Rename** — edit the track name directly in the track list
- **Mute** — toggle the mute checkbox to silence a track without removing it
- **Delete** — click the X button to remove a track and all its clips

### Clip Operations
- **Add Clip** — right-click on a track in the canvas, or use the "+ Add Clip" button
- **Drag** — click and drag clips to reposition them on the timeline
- **Resize** — drag the left or right edge of a clip to change its start time or duration
- **Edit** — right-click a clip to open a detail editor with all clip properties (start, duration, blend in/out, speed, and type-specific fields)
- **Duplicate** — right-click > Duplicate to copy a clip
- **Delete** — right-click > Delete to remove a clip

### Clip Properties
| Property | Description |
|----------|-------------|
| **Start Time** | When the clip begins (seconds) |
| **Duration** | How long the clip lasts (seconds) |
| **Blend In** | Crossfade-in duration at the start |
| **Blend Out** | Crossfade-out duration at the end |
| **Speed** | Playback speed multiplier for this clip |
| **Asset Path** | Animation or audio file path (Animation/Audio tracks) |
| **Target Name** | Target GameObject name (Camera/Activation/Animation tracks) |
| **Event Name** | Event identifier (Event tracks) |
| **Event Data** | String payload for events (Event tracks) |

### Canvas Interaction
| Action | Input |
|--------|-------|
| **Scrub playhead** | Click on the time ruler |
| **Drag clip** | Click and drag a clip body |
| **Resize clip** | Drag the left or right edge of a clip |
| **Zoom** | Mouse scroll wheel to zoom the time scale |
| **Context menu** | Right-click a clip for edit/duplicate/delete options |

---

## Blueprint panel

The **Blueprint** panel edits **Visual behavior graphs** saved as `.blueprint` JSON (typically under `Assets/Blueprints/`). Open it via **Window → New Blueprint Tab**, the command palette entry **Window: New Blueprint Tab**, or **double-click** / **Quick open** a `.blueprint` file in Project.

### Workflow
- **File** — New / Open / Save / Save As; saves version-2 documents (graph + typed variables + functions).
- **Edit** — Undo / Redo (Ctrl+Z / Ctrl+Y), clear, duplicate, delete.
- **Graph → Validate** — Reports type mismatches, pure cycles, and unknown variables.
- **My Blueprint** — Typed **Variables** (Add Get / Add Set from the list) and **Functions** (+ Function; tabs switch between Event Graph and each function).
- **Add node** — Combo + **Add node**, **Insert** menu, or **right‑click** the canvas for a searchable palette.
- **Canvas** — Pan (middle drag), zoom (Ctrl + wheel). **Exec** wires (white) and **data** wires (typed colors) both drag from right-side outputs to left-side inputs. Branch / Sequence / For Loop expose named exec outs.
- **Inspector column** — Title, kind, pin literals for unwired data inputs, and Reflect autocomplete for Get/Set Property nodes.

Graphs are assigned to GameObjects with the **Visual Blueprint** component (**Scripting → Visual Blueprint**) via **Blueprint Asset Path**. See [14 — Visual Blueprints](14_Visual_Blueprints.md) for pins, variables, functions, events, and EventBus details.

**Shipped starters:** `Standard Assets/Blueprints/` (copied to `Assets/Standard Assets/Blueprints/` when standard assets are included). Open **`Standard Assets/Scenes/Blueprint Demos.scene`** for a play-mode walkthrough of all ten starter graphs. See `Standard Assets/Blueprints/README.txt` for the file list.

---

## Shader Editor

The Shader Editor panel provides a visual **Shader Graph v2** workflow with a real GPU material preview.

### Features
- **Node graph canvas** — drag nodes, connect typed data/exec wires on the canvas
- **`ShaderPreviewControl`** — OpenGL **GPU live preview** (sphere / cube / plane), orbit + scroll zoom, optional auto-spin; compiles the same `Surface` `.shader` path as runtime (`ShaderFileParser`, `ShaderPreprocessor`, `MaterialBinder`, studio lighting)
- **Node palette** — Output, TextureSample, Color, Float, Math, Coordinate, Fresnel, Noise, **Property**, **Split**, **Combine**, **UV Transform**, **Time**, **Blend**
- **Toolbar RenderState** — Queue (Opaque / AlphaTest / Transparent), Cull, Lighting (PBR / Unlit) written into the compiled `.shader`
- **Compile & Save** — `ShaderGraphCompiler` emits a **`Surface` `.shader`** file; **Save Graph** stores `.shadergraph` JSON
- **Hot-reload** — saving `.shader` / `.shadergraph` / project GLSL triggers `ShaderHotReloader` (~150 ms debounce); editing built-in engine `.glsl` hot-reloads in dev when `ShaderPreprocessor.DevShadersDirectory` is found

### Workflow
1. Open via **Window → Shader Editor**, double-click a **`.shadergraph`** or compiled **`.shader`** in Project, or **Quick open** either extension
2. Add nodes from **+ Add Node** or the type combo; wire into the **Output** node (BaseColor, Normal, Metallic, Roughness, Emission, Opacity)
3. Tune **Queue / Cull / Lighting** if needed
4. Click **Compile & Save** to write the `.shader` asset and refresh the GPU preview
5. Assign the `.shader` on a `.material` or MeshRenderer; Inspector shows dynamic **MaterialPropertyBag** fields

### Built-In Shader Graph Assets
Located in `Standard Assets/Shader/`:
| File | Description |
|------|-------------|
| `Steel PBR.shadergraph` | Metallic steel with Cook-Torrance BRDF |
| `Crystalline Nebula.shadergraph` | Animated nebula effect |
| `Neon Emissive.shadergraph` | Bright neon glow material |
| `Matte Concrete.shadergraph` | Rough concrete surface |
| `Gold Mirror.shadergraph` | Highly reflective gold |
| `Blue Fresnel Glow.shadergraph` | Fresnel-based edge glow |
| `Shiny Red Metal.shadergraph` | Polished red metallic surface |

---

## Block Studio & 3D Structure Builder

The **Block Studio & 3D Structure Builder** (`PrimitiveBuilderPanel`) is a project-wide system for authoring named, painted primitive blocks with automatic colliders and assembling them into 3D houses/structures that export directly to reusable `.prefab` assets.

**How to open:** Click **Blocks** in the top bar, choose **Window → New ▸ New Block Builder Tab**, or run **`Window: Block Studio & 3D Structure Builder`** in the Command Palette (`Ctrl+Shift+A`). The panel **auto-floats** (`1320 × 800`).

### 1. Project Primitive Library & Face Painter
- Stored project-wide at **`ProjectSettings/primitives.library.json`** (`PrimitiveLibrary`) so every scene shares the same custom primitives and project texture palette.
- **10 procedural shapes**: `Cube`, `Slab`, `Wall`, `Pillar`, `Slope`, `Stairs`, `Archway`, `Cylinder`, `Sphere`, `Cone`, with configurable `Size (X, Y, Z)` and **automatic colliders** (`Box`, `Mesh`, `Trigger`, or `None`) plus optional **Pass-Through (Door)** support.
- **Project Texture Palette**: add textures via **`+ Add Texture…`** or **`Scan Assets/`** to display a thumbnail gallery of all project textures. Click any face directly on the 3D preview block to paint individual sides (`Top`, `Bottom`, `Front`, `Back`, `Left`, `Right`) or toggle **Paint All 6 Sides Together**; tune tint color, roughness, metallic, transparency, and UV tiling.
- **Spawn in Scene** or **Save as .prefab** for any single block.

### 2. 3D Structure Builder & Prefab Export
- Switch to **`2. 3D Structure Builder`** to snap your project primitives onto an interactive 3D grid and build houses, cabins, towers, and props.
- **Tools & shortcuts**: **Place (`1`)**, **Box Fill (`2`)** (click two corners to fill a whole wall/floor), **Paint (`3`)**, **Erase (`4` or quick right-click)**, **Rotate 90° (`R`)**, **Floor Layer Y- / Y+ (`Q` / `E`)**, **Middle-click** eyedropper, **Right-drag** 3D orbit, **Undo/Redo (`Ctrl+Z` / `Ctrl+Y`)**, plus starter **Room** / **Cabin** templates.
- **Export Structure as .prefab**: merges blocks by material (default on, or individual block hierarchy) with automatic colliders and saves `Assets/Prefabs/<Name>.prefab` — ready to drop into any scene or assign to a planet's `LandmarkPOI` node. Also supports saving/loading editable `.structure.json` blueprints under `Assets/Structures/`.

---

## Solar System Creator Panel

The **Solar System Creator** (`SolarSystemCreatorPanel`) provides a dedicated floating world-building workspace for authoring multi-planet systems without manually wiring components.

**How to open:** Click the **Solar System** button in the top bar (next to **Guide**), choose **Window → New ▸ New Solar System Tab**, or run **`Window: Solar System Creator`** in the Command Palette (`Ctrl+Shift+A`). The panel **auto-floats** (`1280 × 780`) so you can edit orbits and planet fields while watching the 3D Scene View update live.

### Workspace layout
- **Top Cosmic Command Bar** — live system summary (`Stars · Planets · Moons · Belts`), **Preset System Generator** (*Earth & Moon*, *Binary Horizon*, *Alien Nebula*, *Inner System (4 Worlds)* with optional **Replace** toggle), and one-click creation buttons: **`+ Planet`** (7 archetypes: *Temperate Ocean*, *Desert World*, *Frozen Tundra*, *Volcanic World*, *Alien Violet*, *Ringed Giant*, *Rocky Moon* placed on non-overlapping orbits), **`+ Moon`**, **`+ Star`**, **`+ Asteroid Belt`**, **`Ensure Playable`** (adds missing Space Skybox, Sun, Main Camera, and Player Spawner), and **`Refresh`**.
- **Left Outliner** — categorized list of Stars, Planets & Moons (with parent/child moon hierarchy and Spawn World badges), Asteroid Belts, and **Scene Environment** (`Skybox & Main Camera`).
- **Center Interactive 3D Space Viewport** (`SolarSystemMapCanvas`) — true **1:1 world-scale** 3D perspective space view with parallax 3D starfield, ecliptic polar grid + RGB X/Y/Z origin axes, 3D orbital circles, vertical elevation drop stems (`Y` height above/below the ecliptic), back-to-front depth-sorted star-lit planet spheres, atmosphere halos, depth-split 3D tilted planetary rings, polar aurora shimmer, volumetric 3D asteroid belt clouds, and live red dashed `⚠ OVERLAP` warnings whenever any envelopes intersect. **Right-drag** (or `Alt + Left-drag`) to orbit 3D camera, **Left-drag** a body to move in 3D XZ (**`Shift + Left-drag`** to move vertically along `Y`), **scroll** to zoom, **middle-drag** / **left-drag empty space** to pan, **double-click** to frame in the 3D Scene View, and use the overlay view pills: **`3D Iso`**, **`Top`**, **`Side`**, **`Fit All`**, **`Fix Overlaps`** (`SolarSystemBuilder.ResolveAllOverlaps`), **`Frame in Scene`**, and **`Scene Setup`**.
- **Right Live Inspector Drawer** — commits edits on **Enter**, **LostFocus**, or slider drag and redraws the Scene View immediately:
  - **Biome Map card** — dropdown of all `.biomegraph` files in `Assets/`, **`+ New Biome Map`** (generates an archetype-tailored `.biomegraph` in `Assets/BiomeGraph/`, assigns & applies it, and opens it in the Biome Graph editor), **`Browse Existing…`**, **`Open in Biome Graph`** (auto-floats the Biome Graph window when opened from a floating Solar System window), and **`Apply / Rebuild`**.
  - **Orbit & World Position** — live-linked `World X/Y/Z`, `Orbit Dist (m)`, and `Orbit Angle°` synced with 3D space dragging.
  - **Planet Terrain & Water fields** — `Radius` (with `Moon 300`, `1×`, `2×`, `5×`, `10×` preset pills), `Seed` (+ **Random**), `SeaLevelFraction`, LOD/chunk budgets, caves/water, climate/geology biases, and water/underwater surface controls. Lightweight fields sync immediately via `PlanetTerrain.SyncLiveConfig`; geometry/climate changes trigger debounced async rebuilds via `PlanetTerrain.RebuildFromSettings` without blocking the UI thread.
  - **Atmosphere, Clouds, Rings & Aurora** — toggle `PlanetAtmosphere`, pick presets, scrub `Time Of Day` live in Edit mode (`PlanetAtmosphere.RefreshPreviewState`), and tune clouds, rings, and polar auroras.
  - **Ecosystem, Weather & Scene Objects** — toggle/configure `PlanetCollider`, `PlanetVegetationSystem`, `PlanetWeatherController`, `PlanetLifeStreaming`, `PlanetFaunaTableBehavior`, and `PlanetPlayerSpawner` (**Make Spawn World**), plus **Place Scene Object on Surface** to spawn primitives (`Cube`, `Sphere`, `Cylinder`, `Cone`, `Empty`) or any `.prefab`/3D model directly onto the planet crust at `(Lat°, Lon°)` aligned to local planet-up.
  - **Stars, Asteroid Belts & Scene Setup** — Kelvin star quick-presets (`Red Dwarf`, `Yellow Sun`, `White Star`, `Blue Giant`), asteroid belt tuning with live debounced `Respawn()`, Space Skybox themes & HDRI picker, and Main Camera **Auto-Fit Far Clip to Solar System**.

---

## Biome Graph Panel

The Biome Graph panel provides a node-based biome authoring workflow for `PlanetTerrain`.

The panel uses the same theme-aware toolbar and rounded `editor-panel` framing as the rest of the editor: a **Graph** path strip (filename + full-path tooltip), a compact action toolbar (horizontally scrollable when the window is narrow), a dark node canvas for contrast, and a framed **Properties** sidebar.

### Features
- **Searchable categorized node picker** — click **+ Add Node** (or right-click the canvas) to search across 73 addable node types (74 total including `Output`) organized by category (`Core & Inputs`, `Math & Shaping`, `Noise & Masks`, `Landforms & Geology`, `Water & Hydrology`, `Climate & Weather`, `Life & Ecosystems`, `Atmosphere & Weather`, `Utilities`) via `BiomeNodeRegistry`
- **Node graph editing** — add/move/connect biome nodes on a zoomable canvas
- **Undo/Redo** — graph-level history (`Ctrl+Z` / `Ctrl+Y`)
- **Validation** — checks for missing output wiring, missing biome layers, circular links, and `GraphMerge` wiring
- **Preview** — equirectangular biome color preview generated from compiled graph data
- **Compile & apply** — compiles graph (including a `CompiledScalarGraph` runtime mask/height program) and applies it to all scene `PlanetTerrain` components
- **File workflow** — save/load `.biomegraph` files. Shipped starter: `Standard Assets/BiomeGraph/PlanetBiomes.biomegraph` with layer textures under `Standard Assets/Planet Textures/` (paths like `Assets/Standard Assets/Planet Textures/...` after project install)
- **Math, noise & utility nodes** — `Remap`, `Curve` (Power/Bias/Gain/EaseIn/EaseOut/S-Curve/Bell), `Clamp`, `Invert`, `Smoothstep`, `CellularNoise` (3D Voronoi/Worley F1/F2-F1/CellId), `ValueNoise`, `PerlinNoise`, `WhiteNoise`, `PeriodicNoise`, `CurlNoise` (FlowX/Y/Z + Magnitude), `HeightBand`, `SlopeCurvature`, and 4-input `GraphMerge` (Life/Scatter/Climate/Atmosphere/Height)
- **Landforms & geology nodes** — `Continent`, `MountainRange` (feeds orographic rain shadow), `Canyon`, `Plateau`, `Terrace`, `Archipelago` (raises ocean islands/atolls), `SandDunes`, `Glacier`, `TectonicPlates`, `Crater`, `Volcano`, `Cliff`, `DomainWarp`, `Erosion`, `Cave`, `CaveBiome` (depth-banded subterranean cavern/tunnel modulation), and `SnowDrift` (baked wind drifts on the crust — not live snowfall; pair with `Season` + planet `PlanetWeatherController` for winter flakes and shader cover in Play)
- **Water & hydrology nodes** — `WaterBody` (Ocean / Lake / Pond), `WaterPath`, legacy `River`, `Shore`, `WaterMerge`, `IceSheet`, `Wetland`, `WaterfallSpring` (highland channels and waterfall feeders run downhill; traces drop under gravity after the lip, keep longer tails, and do not start a second fall on an active path), `Geyser` (geothermal basins, travertine rims, pulsing steam plumes), `LavaRiver` (glowing magma channels that stay in the mesh, charred banks, vegetation clearing), and `CoralReef` (shallow coastal shelves, tropical water tint, coral/fish boost). Toggle **`Voxel Water (3D)`** in the Biome Graph toolbar or on the **`Output`** node (`VoxelWaterResolution`, `Flood Dug Caves`) to build true 3D volumetric Transvoxel water chunks that flood dug canals and caves below the water table.
- **Climate nodes** — `Temperature`, `Moisture`, `Climate`, `RainShadow`, `Season`, `LatitudeBand`, and `Ecotone` (per-pair biome edge noise and blend sharpness overrides)
- **Life, POI & audio nodes** — `FloraLayer`, `ScatterLayer`, `FaunaLayer`, `UnderwaterLife`, `ResourceVein`, `LandmarkPOI` (deterministic prefab/FBX scatter with smoothed terrain pads), `Clearing` (opens forest glades while optionally preserving grass), and `AmbientSoundscape` (biome/day/night/underwater crossfading audio via `PlanetAmbientAudio`)
- **Atmosphere, visual & physics nodes** — `Atmosphere`, `WeatherProfile`, `CloudLayer`, `PlanetaryRings` (tilted annular rings with planet shadow casting), `Aurora` (animated polar nightside curtain ribbons), and `PlanetPhysics` (surface gravity, air drag multiplier, and jump height scale per planet or zone)
- **Vegetation profile management** — select or create vegetation profiles per biome layer (`New`, `Save`, `Delete`, `Reload`)
- **Per-biome vegetation tuning** — `VegetationDensity`, `TreeDensity`, `Patchiness`, and `SeasonalGrowthMultiplier` are exposed directly under profile controls
- **Multi-item grass/tree authoring** — each profile supports multiple weighted grass and tree entries with per-item model path, density multiplier, and scale range
- **Output port scalars** — wire **Life**, **Scatter**, or **Atmosphere** on the Output node to multiply vegetation/fauna density, scatter density, or atmosphere strength at compile time
- **Biome Layer climate box** — optional Min/Max temperature, moisture, and altitude so custom biome names keep distinct Whittaker regions
- Compile also bakes a `PlanetClimateAtlas` (256² per cube face) and a `RecipeHash` that keys the chunk mesh cache.

### Typical workflow
1. Open via **Window → Biome Graph**, double-click a **`.biomegraph`** in Project, or **Quick open**
2. Build or load a graph (`.biomegraph`)
3. Wire biome layers to **Output**, water nodes to **Output.Water**, and optional geology/climate/life nodes (or leave water disconnected for legacy sea-level-only water)
4. Click **Validate** to catch graph issues
5. Click **Compile** to apply updated biome, geology, climate, and water settings to active planets

---

## Profiler Panel

The Profiler panel and Game View HUD display real-time performance metrics:

### Metrics Displayed
| Metric | Description |
|--------|-------------|
| **FPS** | Frames per second (current and average) |
| **Frame Time** | Time per frame in milliseconds |
| **Draw Calls** | Number of GPU draw calls per frame |
| **Vertices** | Total vertex count rendered |
| **Triangles** | Total triangle count rendered (on-screen pass only — shadow cascades are excluded so CSM does not inflate the count) |
| **Planet Chunks** | Active planet quadtree leaves with meshes (Game View HUD when playing) |
| **Script costs** | Per-behavior Update ms when sampling is enabled (Game View HUD + Profiler) |
| **GC / allocation** | Managed allocation rate (smoothed KB/frame, raw this-frame in parentheses), managed heap MB, and cumulative Gen0 / Gen1 / Gen2 collection counts |
| **Pass breakdown** | `FrameProfile` ms per slice (scripts, physics, Shadows, Scene, Planet ground/water/plants/streaming, PostFX, Particles, UI, **other** = editor/compositor wait) in the Profiler panel; while **Playing** with the profiler open, the same buckets are written every ~10 s to `%LOCALAPPDATA%\GameEngine\Logs\editor-*.log` as `[FrameProfile]` lines. Xbox host writes rolling `player.log` reports |
| **GPU** | GPU time per pass (`Shadow`, `Scene`, `Lighting`, `PlanetGround`, `PlanetTrees`, `PlanetGrass`, `Overlays`, `Atmosphere`, `PlanetWater`, `Post`, `Particles`, `Present`, `Ui`) from non-blocking `GL_TIME_ELAPSED` timer queries (a ring of 3 per pass, read only when available, so values lag 1–2 frames). The HUD **Post** line is **Post + Present** (effects chain + final tone map/upscale). Needs desktop GL 3.3+ or OpenGL ES with `GL_EXT_disjoint_timer_query` (often missing on ANGLE) — otherwise shows "unavailable". Recorded for Game View and the player while the profiler is enabled (dynamic resolution can use timers when the profiler is off); off on Xbox UWP |
| **GPU memory (est.)** | Estimated texture and mesh memory with counts (`GpuMemoryStats`, fed by every `GPUTexture` upload and `GPUMesh` buffer upload, released on dispose). Mipmapped textures count 4/3 of the base level; compressed textures use their real size. Raw GL buffers outside those wrappers (UI canvas, particles, auto-instancing) are not counted |

Access the full Profiler panel via **Window > Profiler**.

---

## Build Settings Window

The Build Settings window configures game packaging and platform targeting (Windows, Xbox UWP, Xbox GDK, Linux, macOS, Android). Full pipeline details: [12_Build_Settings.md](12_Build_Settings.md).

### Features
- **Scenes in build** — startup scene is first in the list; only scenes listed here are copied to the player `Data/Scenes/` folder.
- **Platform** — Windows (Avalonia player), **Xbox** (UWP Dev Mode host that launches on console), **Xbox GDK** (native XAudio2 / GameInput / XSAPI when the GDK is installed), Linux, macOS, Android. Xbox family builds are **x64 only**.
- **Configuration** — Debug or Release for the published player / UWP / GDK host.
- **Compression** — affects `Assets.dll` zip packing on Android and Xbox GDK (`None` = store-only, fastest). Does not re-compress already-compressed image/audio/model types. Windows, macOS and Linux builds ship assets as loose files in `Data/Assets`, so the game starts without unpacking.
- **Progress** — determinate percent and step text (scripts → assets → UWP or GDK MSBuild).
- **Assets.dll** — packs **only assets referenced by the scenes in the build list** (material textures and model sidecars included), not the whole `Assets/` tree.
- **Xbox (after first build)** — **Open in Visual Studio** opens the staged UWP `.sln`. Deploy with Target device **Remote Machine** (signed-in user on the console). FullTrust Avalonia MSIX is not used for Xbox. **Package type** is **App** (default) or **Game**. Neither package declares `expandedResources`. A Game deploy still needs Dev Home **App type → Game**. The choice is saved in `ProjectSettings/build.json` as `xboxPackageKind`. Xbox UWP play uses the deferred path when GBuffer and DeferredLight link (forward is the fallback).
- **Android textures** — with **Pre-import meshes and compress textures** on, **Android Textures** is Auto, ETC2, ASTC + ETC2, or Uncompressed. Auto cooks ETC2/EAC KTX2 sidecars and adds ASTC when `astcenc` is available.
- **Xbox GDK** — requires Microsoft GDK + Partner Center **SCID** / **Title Id** / **Sandbox**. Stages `Engine.Player.Gdk` into `Builds/XboxGdk/`. Xbox Live API for scripts: `Game_Engine.Core.Xbox.XboxLive` (null service on the C# player; XSAPI only in the GDK host — never in `Assets.dll`).
- **Build / Build & Run** — produces `Builds/<Platform>/` output; Xbox **Build & Run** opens the UWP `.sln` for Remote Machine deploy; Xbox GDK **Build & Run** launches the native host with `--scid=...`.

Access via **Project > Build Settings**.

---

## Input Remapping

Access via **Settings → Input Remapping**.

### Default Axis Bindings
| Axis | Positive Keys | Negative Keys | Gamepad | Type |
|------|---------------|---------------|---------|------|
| Horizontal | D, Right Arrow | A, Left Arrow | Left stick X, D-pad L/R | Key + analog |
| Vertical | W, Up Arrow | S, Down Arrow | Left stick Y, D-pad U/D | Key + analog |
| Mouse X | — | — | Right stick X | Mouse delta + analog |
| Mouse Y | — | — | Right stick Y (inverted) | Mouse delta + analog |

### Default Action Bindings
| Action | Keyboard / mouse | Gamepad |
|--------|------------------|---------|
| Jump | Space | A |
| Sprint | Left Shift | Left stick click |
| Fire1 (use / attack) | Left mouse | Right trigger |
| Fire2 (place / alt) | Right mouse | Left trigger |
| Interact | E | X |
| Crouch | Left Ctrl | B |
| Inventory | Tab, I | Y |
| HotbarPrevious | Q | LB |
| HotbarNext | ] | RB |

Survival HUD: drop in **`Hotbar.prefab`** + **`Crosshair.prefab`**. Hotbar cycles with LB/RB (and mouse wheel / 1–9). Crosshair is a fixed center reticle and hides the free Xbox stick pointer while active.

### Gamepad (XInput)
Windows polls Xbox-compatible pads every frame (`Input.PollGamepads`, also from `PollHardwareHeldKeys`). Stick **deadzone** and **look stick scale** (look units at full deflection, default 2.5) are at the top of the Axes tab. Gameplay should use `GetAxis` / `GetAction` only — `PlayerMovement` and `RigidbodyPlayer` no longer hardcode WASD.

Rebind listen accepts a key, mouse button, or pad control. Click a chip to remove that binding.

### Axis Smoothing
Axes use acceleration-based smoothing:
- **Sensitivity** — how fast the axis value moves toward the target (default: 6.0)
- **Gravity** — how fast the axis returns to zero when released (default: 12.0)
- **Snap** — if true, axis snaps to zero when input direction reverses (default: true for key axes)
- Mouse axes use raw per-frame deltas with no smoothing; right stick is added through `GamepadLookSensitivity`

### Persistence
Bindings are saved per-project to `ProjectSettings/input.bindings.json` (axes, actions, mouse sensitivity, deadzone, look scale, gamepad sources). Customize in the remapping UI or via `Input.SetAxis()` / `Input.SetAction()`. **Reset to Defaults** restores the built-in keyboard + gamepad map.

Pads use `IInputBackend`: Windows tries **XInput**, then **SDL2**, and initializes **GameInput.dll** when present (`Input.SetGamepadVibration`, `ActiveGamepadIndex`). Mouse wheel in play mode is exposed as `Input.MouseScrollY`. Game View / PlayerView scale pointer coordinates by the window render scale so in-game UI hit-tests match on HiDPI monitors.

---

## Keyboard Shortcuts

| Shortcut | Action |
|----------|--------|
| **Ctrl+S** | Save scene |
| **Ctrl+Z** | Undo (global editor undo/redo via `Edit → Undo`, or local undo inside text boxes and graph/script editors) |
| **Ctrl+Y** / **Ctrl+Shift+Z** | Redo (`Edit → Redo`) |
| **Ctrl+Shift+S** | Save scene as |
| **Ctrl+N** | New scene |
| **Ctrl+O** | Quick Open (find any project file) |
| **Ctrl+Shift+A** | Command palette (includes **Scripts: Compile and Reload Extensions**) |
| **Ctrl+Shift+R** | Reveal the selected object's asset in the Project panel |
| **Ctrl+Shift+B** | Build All scripts (inside the Script Editor window) |
| **Ctrl+X / Ctrl+C / Ctrl+V / Ctrl+D** | Cut / copy / paste / duplicate selected objects |
| **Ctrl+A** | Select all scene objects |
| **Delete** | Delete selected object |
| **F** | Frame selection |
| **Q / W / E / R** | Scene View tools: Hand / Move / Rotate / Scale |
| **F1** | Open the Engine Guide |
| **Ctrl+P** | Play / Stop game (ignored while typing in a text box) |
| **Ctrl+Shift+P** | Pause / Resume |
| **Ctrl+Alt+P** | Step one frame while paused |
| **F5** | Enter Play (does nothing while playing, so games can use F5) |

Custom bindings for registered commands live in `ProjectSettings/editor_shortcuts.json`.

---

## Menu Bar

### Project Menu
| Item | Description |
|------|-------------|
| **New Project** | Create a new project folder with structure |
| **Open Project** | Load an existing project from `project.json` and auto-restore `lastOpenedScenePath` if available |
| **Project hub…** | Open the welcome hub (create/open projects) |
| **New Scene** | Start an empty scene (**Ctrl+N**) |
| **Save Scene** | Save the current scene to `.scene` file (asks for a path only if the scene has never been saved) |
| **Save Scene As…** | Save the current scene under a new path (**Ctrl+Shift+S**) |
| **Load Scene** | Open and load a `.scene` file (also updates `lastOpenedScenePath` in `project.json`) |
| **Recent Scenes** | Reopen a recently used scene in this project |
| **Autosave** | Toggle autosave and set 1/5/10 minute intervals (per-project) |
| **Build Settings...** | Open the Build Settings window |
| **Validate Project** | Run missing-reference checks and print results to Console |
| **Close Project** | Close the current project |
| **Reveal in Explorer** | Open the project folder in Windows Explorer |
| **Recent** | Open recent/pinned projects and pin/unpin current project |

### Edit Menu
| Item | Description |
|------|-------------|
| **Undo / Redo** | Global editor history (size set in **Preferences**) |
| **Cut / Copy / Paste / Duplicate / Delete** | Scene selection clipboard operations (all undoable) |
| **Select All / Frame Selected** | Select every visible scene object / frame the selection in the Scene View |
| **Play / Stop, Pause / Resume, Step Frame** | Same as **Ctrl+P**, **Ctrl+Shift+P**, **Ctrl+Alt+P** |
| **Preferences…** | Editor preferences: welcome hub, standard assets, Clear on Play, Error Pause, Console collapse, script editor options, auto-refresh assets, snap increments, undo history size |

### Assets Menu
| Item | Description |
|------|-------------|
| **Create ▸ Folder / C# Script / Material** | Create in the folder selected in the Project panel (or `Assets`) |
| **Import New Asset…** | Copy files into the selected folder |
| **Reveal in Explorer** | Show the selected asset (or `Assets`) in Windows Explorer |
| **Refresh** | Rescan the Project tree from disk |

### GameObject Menu
| Item | Description |
|------|-------------|
| **Create Empty / Create Empty Child** | New empty object at the root / under the selection |
| **3D Object, Light, Camera, Audio Source, 2D Sprite, UI** | Create preset objects (undoable, selected after creation) |

### Window Menu
| Item | Description |
|------|-------------|
| **Reset Layout** | Restore default panel arrangement (floating panels are docked back first) |
| **Layout Presets** | Save / load up to three custom layouts (Preset 1–3) |
| **New ▸** | Open another tab: Scene, Game, Inspector, Hierarchy, Project, Console, Animation, Timeline, Profiler, Shader Editor, Biome Graph, **Solar System** (auto-floats `SolarSystemCreatorPanel`), Blueprint (`.blueprint` assets), Extensions Status, plus **Add-on panels** from extensions |

### Settings Menu
| Item | Description |
|------|-------------|
| **Input Remapping** | Open the Input Remapping window |
| **Physics Layers…** | Edit layer names and the collision matrix (`ProjectSettings/physics.layers.json`) |
| **Quality Settings…** | Preset, shadows, MSAA (forward), render scale, dynamic resolution, TAA/SSR/AO modes, FSR, clustered lights, post toggle, Color space (Linear / Gamma), per-platform tier (`rendering.json`) |
| **Audio Mixer…** | Edit mixer groups (`ProjectSettings/audio.mixer.json`) |
| **Bake NavMesh** | Bake navigation data for the open scene |
| **Clear Console on Play** | Toggle: clear the Console each time Play starts |
| **Script editor: line numbers / word wrap** | Toggles for the built-in Script Editor |

### Help Menu
| Item | Description |
|------|-------------|
| **Guide** (F1) | Open the Engine Guide window |
| **About Engine 1.0.3 Orrery...** | Version information |

### Extension Menus
Additional menus appear dynamically when editor extensions are compiled. Each `EditorExtension` class can add top-level menus with items, separators, sub-menus, toggles, and command invocations.

---

## Planet Atmosphere Authoring

To author atmosphere and clouds for a planet:

1. Select your planet root object with `PlanetTerrain`
2. Add `PlanetAtmosphere` from the Environment component list
3. Tune atmosphere properties (height, blend, scattering controls, tints)
4. Tune cloud properties (coverage, density, detail, speed, softness)
5. Optionally set `UseDirectionalLight` or provide a per-planet sun override

Important:
- Planet atmosphere/clouds are not driven by `Skybox`.
- `Skybox` still controls world background sky only.
- You can keep a `Skybox` for scene backdrop while each planet has distinct atmosphere settings.

---

## Block Studio Play-Mode Building, Prefab Stage & Workflow Upgrades

- **Block Studio PBR & Live Sync:** `FacePaint` supports Normal, Roughness, and Emissive texture maps, Emissive Intensity, and per-face UV Rotation/Offset. `PrimitiveDefinition` includes shape-aware `PrimitiveSocket` snap points (`DefaultSocketsFor`), **Place in Scene**, and **Sync to Scene** (`PrimitiveMeshBuilder.SyncLibraryToScene`) to propagate block edits to existing scene instances live.
- **Play-Mode Base Building (`StructureBuilderBehavior`, `StructurePersistence`):** Players can cycle (`[`/`,`, `]`/`.`), rotate (`R`), snap-place (`B`), and demolish (`X`) `PrimitiveLibrary` blocks directly onto spherical planet surfaces (auto-aligned to local `PlanetSurfaceFrame` up) during Play mode, persisted per planet/scene (and routed to per-game save folders in shipped players, with `primitives.library.json` included by `BuildAssetCollector`).
- **Isolated Prefab Stage (`PrefabStage`):** Double-clicking a `.prefab` in the Project panel opens it in an isolated stage (snapshotting the open scene so nothing is lost) with a top **Save Prefab / Save & Exit / Exit Prefab** banner, nested prefab link preservation, and override-preserving instance refresh (`PrefabInstanceMerge`) upon return.
- **Console → Script Jump & Hot-Reload State Preservation:** Double-clicking (or right-clicking → **Open Source**) a Console error/stack-trace entry jumps straight to the file and line in `ScriptEditorWindow`. `ScriptTypeReload` snapshots and restores `[Persist]` and public serializable fields/properties across Roslyn hot-reloads.
- **Automated Smoke Perf Reports (`SmokePerfBudget`):** `Engine.Player --smoke <build.json> --smoke-report <path.json> [--smoke-budget <budget.json>]` records per-frame timings, allocations, and `FrameProfile` part averages to JSON (uploaded by `.github/workflows/tests.yml` on CI) and optionally enforces perf budgets.
- **Planet Surface Bake Progress Pill (`PlanetSurfaceBakeJob`):** While a large planet cubemap bakes in the background, the top bar displays a live progress pill with percentage and estimated remaining time; bakes survive Play/Stop scene reloads and checkpoint finished faces to disk.

