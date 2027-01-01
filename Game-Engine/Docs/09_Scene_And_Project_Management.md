# Game Engine — Scene and Project Management

## Projects

### What Is a Project?
A project is a folder on disk containing all game assets, scenes, scripts, configuration, and compiled assemblies. The `project.json` file at the root identifies the folder as an engine project and stores metadata.

### Project Structure
```
MyGame/
├── project.json            # Project metadata (ID, name, paths, timestamps)
├── Assets/                 # All game assets
│   ├── Models/             # 3D models (FBX, OBJ, glTF, GLB, DAE)
│   ├── Textures/           # Image files (PNG, JPG, BMP)
│   ├── Materials/          # Material definitions (.material)
│   ├── Scripts/            # C# game scripts (.cs)
│   ├── Animations/         # Bone animation data (.boneanim)
│   └── Terrain/            # Auto-generated terrain data (.terrain.json)
├── Scenes/                 # Scene files (.scene)
├── Packages/               # Editor extensions and reusable scripts (.cs)
├── Builds/                 # Compiled script assemblies (auto-generated)
│   └── EditorScripts_<timestamp>.dll
├── ProjectSettings/        # Project-level settings
│   ├── input.bindings.json # Input axis and action bindings
│   ├── physics.layers.json # Named layers + collision matrix
│   └── audio.mixer.json    # Mixer group volume/mute
└── Temp/                   # Temporary working files
```

### project.json
```json
{
  "id": "a1b2c3d4-e5f6-7890-abcd-ef1234567890",
  "name": "MyGame",
  "rootPath": "C:/Users/Developer/Projects/MyGame",
  "version": 1,
  "engineVersion": "1.0.3",
  "createdUtc": "2026-01-15T10:30:00Z",
  "modifiedUtc": "2026-02-14T14:20:00Z",
  "lastOpenedScenePath": "Scenes/Main.scene",
  "autosaveEnabled": false,
  "autosaveIntervalMinutes": 5
}
```

| Field | Type | Description |
|-------|------|-------------|
| `id` | GUID | Unique project identifier (auto-generated) |
| `name` | string | Human-readable project name |
| `rootPath` | string | Absolute path to the project folder |
| `version` | int | Project schema version |
| `engineVersion` | string | Engine version used by the project |
| `createdUtc` | DateTime | When the project was created |
| `modifiedUtc` | DateTime | Last modification timestamp (updated by `TouchModified()` and other project writes) |
| `lastOpenedScenePath` | string \| null | Last scene opened in the editor. Stored as project-relative path when possible, and restored on project open if the file still exists |
| `autosaveEnabled` | bool | Enables/disables periodic autosave for this project |
| `autosaveIntervalMinutes` | int | Autosave interval in minutes (`1-60`, editor menu offers 1/5/10 presets) |

**Crash-safe writes:** `ProjectService` writes `project.json` atomically (temp file + replace) so a crash mid-save does not leave a zeroed or truncated manifest. On open, if the file is unreadable or all-NUL, the service attempts **auto-recovery** from a valid scene path or prompts reconstruction; backups may be saved as `project.json.nul.bak`.

### Project Lifecycle

| Action | Menu | Description |
|--------|------|-------------|
| **New Project** | File > New Project | Creates the folder structure, `project.json`, and all subdirectories |
| **Open Project** | File > Open Project | Loads `project.json`, input bindings, compiles extensions, restores last scene |
| **Close** | File > Close | Closes the current project and clears editor state |

### Opening a Project
When a project is opened, the following sequence executes:

1. `project.json` is read and validated; project folders are ensured; rendering settings, localization, and engine-version checks run
2. `AssetDatabase` is reset; a **deferred** full fingerprint of `Assets/` and `Scenes/` is queued (runs after the hierarchy paints — see step 8)
3. `ProjectOpened` fires — input/physics/audio hooks, extension menus, Inspector persisted-script load, Project panel refresh (lazy tree), dock layout restore
4. Trust prompt (if needed) for the project path
5. **Editor scripts:** if no `EditorScripts_*.dll` exists yet and sources are stale, Roslyn compiles `Assets/` + `Packages/` first; otherwise the newest DLL is loaded from memory. After the scene is up, a second pass may compile when sources are stale (async)
6. `ExtensionService.RefreshForCurrentProject()` — skips collectible unload/GC when no hot assemblies changed (same DLL stamp fast-path)
7. **Last scene (editor reveal):** `LoadSceneForEditorAsync` runs:
   - `SceneService.BeginEditorReveal()` — `DeferPlanetHeavyInit`, `EditorRevealPending`, and `DeferPlanetVegetationImport` stay true until reveal ends
   - `LoadFromFile` parses/instantiates the scene; `PlanetTerrain` defers heavy init; vegetation hydrate is scheduled but waits until reveal and surface bakes finish
   - **Hierarchy-first paint** (`PaintEditorUiAsync` at Background priority) — Scene/Game views **clear only** (no `RenderGPU` / material rebind) while `EditorRevealPending` is set
   - Each `PlanetTerrain.EnsureInitializedForEditor()` runs with **async** surface bakes, with a paint between planets. Every planet starts its cache load or bake on this pass, and the top-bar bake pill shows progress
   - `EndEditorReveal()` clears defer/reveal flags and requests a Scene frame; `ApplyProjectOpenedAfterCreateOrOpen` then calls `StartPendingAssetRefresh()` to fingerprint assets in the background
8. Hierarchy and Project panels show the new scene; Console logs `[ProjectOpen] Hierarchy objects ready` then `Hierarchy and scene ready`

A failed mid-open script compile keeps the previous good DLL when possible, still attempts scene restore, then shows the compile error dialog.

See also [02 — Editor Guide → Opening a project (large scenes)](02_Editor_Guide.md#opening-a-project-large-scenes).

### ProjectService API

| Method/Property | Description |
|-----------------|-------------|
| `CreateNew(path, name)` | Create a new project with folder structure |
| `Open(path)` | Load an existing project from `project.json` |
| `Close()` | Close the current project |
| `TouchModified()` | Update the `ModifiedUtc` timestamp |
| `RememberLastOpenedScene(path)` | Persist the last opened `.scene` path to `project.json` |
| `GetLastOpenedSceneAbsolutePath()` | Resolve persisted `lastOpenedScenePath` to an existing absolute path |
| `StartPendingAssetRefresh()` | Start background `AssetDatabase` fingerprint after editor reveal (no-op if none pending) |
| `UpdateAutosaveSettings(enabled, minutes)` | Persist per-project autosave toggle + interval |
| `SelectAssetForInspector(path)` | Switch the Inspector to **asset** mode for `.material` / `.mat`, `.prefab`, supported model files, and image textures (preview + import/instantiate actions). Cleared when scene selection changes unless Inspector **Lock** is enabled. |
| `MaterialsLoad(path)` | Load a material from a `.material` file |
| `RootPath` | Current project root directory |
| `AssetsPath` | Path to the `Assets/` folder |
| `ScenesPath` | Path to the `Scenes/` folder |
| `BuildsPath` | Path to the `Builds/` folder |

---

## Scenes

### What Is a Scene?
A scene is a JSON file (`.scene`) containing the complete hierarchy of GameObjects, their components, and all serialized property data. Scenes represent a single level, environment, or state of the game.

### Scene Lifecycle

| Action | How | Shortcut |
|--------|-----|----------|
| **Save** | File > Save Scene | Ctrl+S |
| **Load** | Double-click `.scene` in Project Panel | — |
| **New** | Project Panel **Empty Scene**, or **+** > New Scene | — |

### Dirty State + Unsaved Guard
- Scene changes now track a dirty flag.
- Project open/new/close and scene load operations prompt if there are unsaved changes.
- Saving a scene clears dirty state and updates the current scene path.
- Autosave runs only when dirty and autosave is enabled for the project.

### Autosave and crash recovery
- **Autosave** (`AutosaveEnabled` in `project.json`, on by default; older projects without the field get it on) never overwrites your scene. Every few minutes, while not in Play mode, it writes a recovery copy to `<project>/Temp/Recovery/` (`<scene>.<hash>.scene` plus a `.meta.json` with the original path, time and reason).
- **On a crash** (unhandled exception on any thread), the log is flushed, a minidump is written next to it (Windows, last 3 kept), and an emergency recovery copy of the open scene is written the same way.
- **UI-thread exceptions** that are not fatal are logged and shown as a notification instead of closing the editor. Fatal ones (out of memory, access violation, stack exhaustion, invalid program) still end the process after writing the crash data.
- **Next time the project opens**, recovery copies newer than their scene file (or of an untitled scene) are offered: **Restore** loads the copy (marked unsaved, original path kept), **Discard** deletes it, **Later** keeps it for the next open. Saving the scene deletes its recovery copy.

### File format versions and backups
- Scenes, prefabs, materials, shaders, shader graphs, biome graphs and save files carry a format `version`. Older files are upgraded on load by registered JSON migrations (`FormatMigrations`, e.g. `SceneSerialization.Migrations.Register(fromVersion, node => ...)`).
- A file written by a **newer** engine still loads (with a warning that unknown data may be missing), but saving never replaces it: the save goes to a sibling such as `Main (format 2).scene` (`FormatVersionGuard`).
- `project.json` records the `EngineVersion` that last saved it. Opening a project from a newer engine shows a warning notification.
- Every atomic save keeps the previous file as `<file>.bak`. When a scene, prefab or save does not parse, the `.bak` is used instead and a notification says so.
- A scene is fully read and parsed before the open scene is replaced, so a corrupt file never leaves you with an empty scene.

### Missing scripts
A component whose type cannot be found (script deleted, renamed, not compiled, or Restricted Mode) loads as a **Missing script** placeholder that keeps the type name and every saved property; saving writes them back unchanged, and the real component returns once the type exists again. Renames are handled with `[MovedFrom("Old.Namespace.OldName")]` on the class and `[FormerlySerializedAs("oldName")]` on a property (see 06_Scripting_And_Extensibility).

### Scene Format
Scene files are camelCase JSON, **`version`: 2**, with a **`root`** array. Transforms use **`localPosition`** / **`localRotationEuler`** / **`localScale`**. Behavior types are assembly-qualified names.
```json
{
  "version": 2,
  "root": [
    {
      "name": "Main Camera",
      "transform": {
        "localPosition": [0, 5, 10],
        "localRotationEuler": [0, 0, 0],
        "localScale": [1, 1, 1]
      },
      "behaviors": [
        {
          "type": "Game_Engine.Core.Component.Camera, Game_Engine, Version=1.0.3.0, Culture=neutral, PublicKeyToken=null",
          "properties": {
            "FieldOfView": 60,
            "Near": 0.1,
            "Far": 1000,
            "IsMain": true
          }
        }
      ],
      "children": []
    },
    {
      "name": "Directional Light",
      "transform": {
        "localPosition": [0, 10, 0],
        "localRotationEuler": [50, -30, 0],
        "localScale": [1, 1, 1]
      },
      "behaviors": [
        {
          "type": "Game_Engine.Core.Component.Light, Game_Engine, Version=1.0.3.0, Culture=neutral, PublicKeyToken=null",
          "properties": {
            "Type": 0,
            "Intensity": 1.0,
            "Color": "#FFFFFFFF",
            "CastShadows": true
          }
        }
      ],
      "children": []
    }
  ]
}
```

### Serialization Rules

| Category | Rule | Format |
|----------|------|--------|
| **Properties** | Only `[Persist]`-marked properties are saved | Varies by type |
| **Meshes** | Saved by `ModelPath` reference; raw geometry only saved if no model path exists | String path |
| **Materials** | Saved by `MaterialPath` reference to `.material` file | String path |
| **Textures** | Saved as project-relative file paths | String path |
| **Colors** | Saved as hex strings | `#RRGGBBAA` |
| **Vectors** | Saved as JSON arrays | `[x, y, z]` |
| **Enums** | Saved as string names | `"Directional"` |
| **Booleans** | Saved as JSON booleans | `true` / `false` |
| **Numbers** | Saved as JSON numbers | `42`, `3.14` |
| **Lists** | Saved as JSON arrays | `[...]` |
| **Children** | Recursively nested in `Children` array | Nested objects |

### SceneSerialization Internals
The `SceneSerialization` class handles conversion between live `GameObject` hierarchies and JSON DTOs:

**Serialize (Save):**
1. Walks the scene graph depth-first
2. Creates DTOs for each GameObject (name, enabled, **tag**, **layer** when not defaults, transform, children)
3. Creates DTOs for each Behavior (type name, persisted properties)
4. Resolves file paths to project-relative format
5. Writes atomically via `AtomicFile.WriteAllTextAtomic` (writes to a temp file, flushes to disk, rotates the previous file to `.bak`, and atomically replaces the target so a crash never leaves a 0-byte or half-written file). Project manifests (`project.json`), materials (`.material`), shaders (`.shader`), planets (`.planet`/`.planetvox`), biome graphs (`.biome`), shader graphs (`.shadergraph`), blueprints (`.blueprint`), prefabs (`.prefab`), and runtime saves also use atomic writes.

**Deserialize (Load):**
1. Reads JSON via `AtomicFile.ReadAllTextWithBackupFallback` (automatically recovers from `.bak` with a warning if the primary file is missing or 0 bytes) and creates DTO objects
2. Creates `GameObject` instances with names
3. Instantiates `Behavior` components by type name (supports both built-in and scripted types)
4. Sets all `[Persist]` properties from the DTO data
5. Resolves model paths → loads meshes via registered resolvers
6. Resolves material paths → loads materials via registered resolvers
7. Calls `PostDeserialize()` on all components
8. Rebuilds the hierarchy (parent-child relationships)

**Registered resolvers (from `Program.cs` / `PlayerBootstrap.cs`):**
- `ResolveMeshesFromModelPath` — multi-mesh resolver using `ModelImporter.LoadModelMeshParts()` (binary disk cache with Assimp fallback)
- `ResolveMeshFromModelPath` — single-mesh fallback (returns first mesh)
- `ResolveMaterialFromPath` — material resolver via `ProjectService.MaterialsLoad()`

---

## SceneService

The `SceneService` manages the runtime scene graph and provides change notification.

### Editor reveal flags (project / editor scene open)

| Flag | Purpose |
|------|---------|
| `DeferPlanetHeavyInit` | `PlanetTerrain` skips `Initialize()` during instantiate until the editor ends planet deferral |
| `EditorRevealPending` | Scene/Game views clear and return; planet LOD/vegetation ticks and material rebind are skipped |
| `DeferPlanetVegetationImport` | Synchronous `.planet` vegetation import and graph-triggered `.planet` saves are skipped until reveal ends |

`BeginEditorReveal()` / `EndEditorReveal()` bracket editor loads from `MainWindow.LoadSceneForEditorAsync`. Play-mode and `SceneManager` loads leave these flags false.

| Member | Type | Description |
|--------|------|-------------|
| `Root` | `ObservableCollection<GameObject>` | Top-level scene objects |
| `Changed` | `event` | Fired when the scene is modified (property changes, add/remove) |
| `SaveToFile(path)` | method | Serialize the scene to a `.scene` JSON file |
| `LoadFromFile(path)` | method | Deserialize a `.scene` file and replace the current scene |
| `Add(go)` | method | Add a GameObject to the root collection |
| `Remove(go)` | method | Remove a GameObject from the root collection |
| `NotifyChanged()` | method | Manually trigger a scene change notification |
| `RebuildVegetation()` | method | Rebuild grass/vegetation instances on scene load |

The `Root` collection uses `ObservableCollection` so the Hierarchy panel automatically updates when objects are added or removed.

---

## Undo / Redo

### How It Works
`UndoService` implements a **command pattern** with two stacks:

```
[Undo Stack]  ←── Exec(cmd) pushes here
[Redo Stack]  ←── Undo() pops from undo, pushes here
```

| Action | Shortcut | Description |
|--------|----------|-------------|
| **Undo** | Ctrl+Z | Pops the last command from the undo stack, calls `Undo()`, pushes to redo stack |
| **Redo** | Ctrl+Y | Pops the last command from the redo stack, calls `Do()`, pushes to undo stack |

### ICmd Interface
```csharp
public interface ICmd
{
    void Do();    // Apply the change
    void Undo();  // Reverse the change
}
```

### PropertyChangeCmd
The most common command type. Records the old and new value of a property on any object:

```
PropertyChangeCmd:
  Target: gameObject.Transform
  Property: "Position"
  OldValue: (0, 0, 0)
  NewValue: (5, 0, 0)
```

### After Each Undo/Redo
The following refresh operations occur:
1. `SelectionService.Touch()` — re-raises selection `Changed` without changing the selection set (does not bump `SelectionService.Version`)
2. `SceneService.NotifyChanged()` — triggers a scene repaint in all views

`PropertyChangeCmd` raises `PropertyChanged` on the edited target after applying values, so inspector fields bound to those properties update **in place** without a full inspector rebuild.

### UndoService API
| Method | Description |
|--------|-------------|
| `Exec(ICmd)` | Execute a command and push to undo stack (clears redo stack) |
| `Undo()` | Undo the last command |
| `Redo()` | Redo the last undone command |
| `RefreshUI()` | Force Inspector and Scene refresh |
| `Clear()` | Clear both stacks |
| `BeginPlaySession()` / `EndPlaySession(remap)` | Save the edit-mode stacks on Play and restore them on Stop (see below) |

### Undo across Play / Stop
Pressing **Play** saves the edit-mode undo/redo stacks; edits made during Play get their own stacks. On **Stop**, the scene is rebuilt from the snapshot, then the saved stacks are restored and every command's object references are remapped onto the restored objects (`PlayModeUndoRemap`: matched by hierarchy position and name, Transforms and behaviors by type order). So Ctrl+Z after Stop undoes your last edit-mode change. Play-time undo entries are discarded on Stop. Additively loaded scene roots are not remapped.

Multi-object Inspector edits apply as one command; asset rename/move (`AssetReferenceRewriter.MoveAssetUndoable`) is one command that moves the file back and rewrites references again.

---

## Selection

### SelectionService
Tracks the currently selected GameObjects with **multi-select support**:

| Member | Type | Description |
|--------|------|-------------|
| `Current` | `GameObject?` | The primary selected object (or null) |
| `Selected` | `List<GameObject>` | All selected objects (for multi-select) |
| `IsMultiSelect` | `bool` | True when multiple objects are selected |
| `Version` | `int` | Increments when the selection **set** changes (`Set`, `Add`, `Remove`, `Clear`, `SetMultiple`); unchanged by `Touch()` |
| `Changed` | `event` | Fired when selection changes or on `Touch()` |
| `FrameRequested` | `event` | Fired when UI requests Scene View camera focus for a specific object |

### Selection Methods
| Method | Description |
|--------|-------------|
| `Set(go)` | Select a single object (clears previous selection) |
| `Add(go)` | Add an object to the multi-selection |
| `Remove(go)` | Remove an object from the multi-selection |
| `Toggle(go)` | Toggle an object in/out of the selection |
| `SetMultiple(list)` | Replace the selection with a list of objects |
| `Clear()` | Deselect everything |
| `Touch()` | Re-fire `Changed` without changing selection or bumping `Version` (undo refresh, gizmo drag); inspector skips full rebuild when `Version` is unchanged |
| `RequestFrame(go)` | Request Scene View to frame/focus an object (used by Hierarchy selection) |

### Selection Flow
```
User clicks in Scene View
    │
    ▼
Raycast against scene meshes (Möller-Trumbore)
    │
    ▼
Find closest hit → get owning GameObject
    │
    ▼
SelectionService.Set(hitObject)
    │
    ├─► Inspector Panel updates (shows properties of selected object)
    ├─► Hierarchy Panel highlights the corresponding tree node
    ├─► Scene View shows transform gizmos on the selected object
    └─► Changed event fires (notifies all listeners)
```

**Multi-select:** Hold Ctrl while clicking to add/remove objects from the selection. The Inspector shows shared properties when multiple objects are selected.

**Hierarchy integration:** Clicking an item in the Hierarchy selects it and requests Scene View framing. For multi-select, Scene View frames the first selected object.

**Scene View quality-of-life:** selection framing uses a short smooth camera interpolation instead of an instant snap.

---

## Play Mode Snapshots

When pressing **Play** in the Game View, the engine creates a snapshot of the entire scene to allow safe experimentation during play mode.

### Play Mode Lifecycle

**Press Play:**
1. The entire scene graph is serialized to a temporary JSON snapshot
2. All material texture data is captured (textures can be modified at runtime)
3. The game loop starts — all Behaviors receive `Awake()` then `Start()`
4. `Update()`, `FixedUpdate()`, `LateUpdate()` run each frame
5. Input is routed to the Game View, physics simulation runs
6. Audio sources begin playback (if `PlayOnAwake` is set)
7. Particle emitters begin emitting
8. Animators start their default animation state
9. Scene View stays live and renders the runtime scene from the editor camera for in-editor inspection

**Press Stop:**
1. The game loop stops
2. All Behaviors receive `OnDisable()` then `OnDestroy()`
3. All audio playback is stopped (`AudioManager.StopAll()`)
4. The scene is **deserialized from the snapshot**, restoring the exact pre-play state
5. Material textures are restored
6. The selection, hierarchy, and inspector are refreshed
7. Coroutines and pending `Invoke` calls are cleared; the edit-mode undo history is restored (see **Undo across Play / Stop**)

This ensures that **runtime changes don't persist** — moved objects, modified properties, spawned/destroyed objects all revert on stop.

**Animator and Animation panel:** Before the snapshot is taken, each `Animator`'s runtime state machine is synced into `StateList` / `TransitionList` so Idle, Walk, Run, and other bone states survive Play → Stop. Save the scene to write those lists into the project `.scene` file permanently. Older scenes without saved states can still recover clips from the model's `{ModelName}_Animations/` folder when the `Animator` is rebuilt in the editor.

### Terrain Data During Play/Stop
Terrain data (heights, layers, splatmaps) persists across play/stop cycles because it's stored on disk:

| Phase | Terrain Behavior |
|-------|------------------|
| **Before Play** | Terrain data already saved to `.terrain.json` (auto-saved after each brush stroke) |
| **During Play** | Runtime terrain modifications are possible but transient |
| **After Stop** | Scene restored from snapshot; `Terrain.OnEnable()` reloads from `.terrain.json` |

Editor terrain sculpting (done in Scene View) is always preserved. Runtime terrain modifications during play mode are discarded on stop.

---

## Logging

### Log Levels
The `Log` class provides global logging with 5 severity levels:

| Method | Level | Console Color | Description |
|--------|-------|---------------|-------------|
| `Log.Info(msg)` | Info | Blue | General information |
| `Log.Warning(msg)` | Warning | Yellow | Non-critical issues |
| `Log.Error(msg)` | Error | Red | Errors and exceptions |
| `Log.Success(msg)` | Success | Green | Completed operations |
| `Log.Debug(msg)` | Debug | Gray | Debug output |

### Usage from Scripts
```csharp
// From a Behavior (instance methods)
LogInfo("Player spawned at " + gameObject.Transform.Position);
LogWarning("Health is low: " + health);
LogError("Failed to load resource: " + path);

// From anywhere (static methods)
Log.Info("Scene loaded successfully");
Log.Error("Compilation failed with 3 errors");
```

### Console Panel
All log messages appear in the Console Panel with:
- Color-coded severity icons
- Timestamp
- Source information
- Scrollable message list
- Command input field (`help`, `clear`, `log <message>`)

---

## Default Scene

When a project is opened with no existing scene, a default scene is created to provide a starting point:

| Object | Components | Details |
|--------|------------|---------|
| **Skybox** | Skybox | Gradient sky (top: #1f1f1f, bottom: #0a0a0a), ambient: 0.9, sun elevation: 45° |
| **Main Camera** | Camera | Perspective, FOV 60°, near 0.1, far 1000, at position (0, 5, -10) |
| **Directional Light** | Light | Directional, white, intensity 1.0, shadows enabled |
| **Cube** | MeshFilter + MeshRenderer | Default cube mesh with white material |

This gives users immediate visual feedback with basic lighting, a skybox, and an object to interact with.

---

## Audio System

### AudioManager
The `AudioManager` provides global audio management:

| Feature | Description |
|---------|-------------|
| **Volume Channels** | Master, Music, SFX — independent volume control |
| **Component Registry** | Tracks all `AudioSource` components in the scene |
| **Listener Management** | Single active `AudioListener` per scene |
| **Global Control** | `PlayOneShot()`, `StopAll()`, `PauseAll()`, `ResumeAll()` |
| **Game pause** | `IsGameplayPaused` follows `Time.paused`, `Time.timeScale == 0` and the editor Pause button (`SetHostPaused`); applied once per frame. Sources with `AudioSource.IgnorePause` keep playing |

### AudioBackend
Low-level audio playback on Windows via **NAudio 3.0.1** (non-Windows `Engine.Player` builds use OpenAL). `.ogg` is decoded by **NVorbis** everywhere and `.mp3` by **NLayer** off Windows (both fully managed NuGet packages shipped with every player); `.flac`/`.aiff` need the Windows codecs:

| Feature | Description |
|---------|-------------|
| **Background decode** | `Play()` never blocks: uncached clips decode on the thread pool and start when ready; `Preload()` warms the cache (AudioSource does this in `Awake`) |
| **Streaming** | `AudioClipLoadMode.Auto` streams compressed files > 1 MB and uncompressed files > 10 MB (`AudioLoadPolicy`) through a ~2 s ring buffer filled by a decoder thread; `Streaming` / `DecompressOnLoad` force either path |
| **Decoded clip cache** | `AudioClipCache` decodes `.wav`/`.mp3`/`.ogg` once into shared `44.1 kHz` stereo IEEE-float PCM; LRU eviction (`MaxCacheBytes`, default 256 MB); `ClearCache()` on project close / shutdown |
| **Shared output device** | One `WaveOutEvent` + hierarchical `MixingSampleProvider` bus graph — voices are `CachedSoundSampleProvider` / `StreamingSoundSampleProvider` instances, not one `WaveOut` per sound |
| **Mixer routing** | `AudioSource.MixerGroup` (or `Channel` fallback) routes each voice into named `AudioMixer` groups up to **Master**, then through per-group `AudioMixerGroupProvider` DSP |
| **AudioHandle** | Wraps playback state with volume, pitch, pan, loop, pause, resume, stop |
| **Path resolution** | Tries absolute, project-relative, Assets folder, filename search |
| **Auto-cleanup** | Active voices remove themselves when playback completes |

### Spatial Audio
`AudioSource` components support 3D spatial audio:
- **Distance attenuation** — `RolloffMode` `Linear` (default), `Logarithmic` (inverse distance) or `Custom` (`CustomRolloffCurve` keys)
- **Stereo panning** — sounds pan left/right based on the listener's world orientation; `Spread` (0–360°) narrows the panning
- **Doppler** — `DopplerLevel` shifts pitch from the source/listener approach speed (clamped to one octave)
- **SpatialBlend** — 0.0 = full 2D (no spatialization), 1.0 = full 3D
- **Min/Max Distance** — configurable attenuation range
- **Channel routing** — each source belongs to Master, Music, or SFX channel when `MixerGroup` is empty
- **MixerGroup** — optional group name (`SFX`, `Music`, `Footsteps`, etc.) for hierarchical volume and real-time effects

Volume computation: `finalVolume = sourceVolume × channelVolume × masterVolume × mixerGroupEffectiveVolume × distanceAttenuation × occlusion`

### AudioMixer
Hierarchical audio mixing system with group-based volume control and effects:
- **Groups** — organize audio sources into named groups (Music, SFX, Ambient, etc.)
- **Volume control** — per-group volume with master bus
- **Effects** — per-group audio effects (reverb, EQ, compression)
- **Integration** — works with `ReverbZone` components for spatial reverb
- **Persistence** — **Settings → Audio Mixer…** edits groups; **Save** writes `ProjectSettings/audio.mixer.json`. Game View **Mute** toggles the Master group.

---

## Wind System

The `WindSystem` provides global wind parameters for vegetation animation:

| Property | Type | Description |
|----------|------|-------------|
| `Direction` | `Vector3` | Global wind direction (normalized) |
| `Strength` | `float` | Wind strength multiplier |
| `Turbulence` | `float` | Turbulence intensity |
| `Speed` | `float` | Wind animation speed |

Wind affects:
- **Tree** components — vertex displacement modulated by height
- **VegetationPainter** — grass sway animation
- Configured globally and read by the GPU shader via uniforms

---

## Profiler

The `Profiler` class tracks per-frame performance metrics:

| Metric | Description |
|--------|-------------|
| `FPS` | Current frames per second |
| `FrameTime` | Time per frame in milliseconds |
| `DrawCalls` | GPU draw calls per frame |
| `VertexCount` | Total vertices rendered |
| `TriangleCount` | Total triangles rendered (on-screen pass only) |
| `ShadowPassDepth` | Internal counter while shadow maps are drawn; draw/triangle/batch stats are suppressed so cascaded shadow passes do not multiply HUD counts |
| `GpuPassTimers` | GPU time per pass: latest, average (`GetAverageMs`) and slowest (`GetMaxMs`) since the last window reset |
| `FrameProfile` | Per-pass frame time buckets (scripts, physics, Shadows, Scene, Planet*, PostFX, Particles, UI, other) in the Profiler panel; editor `[FrameProfile]` log lines while playing with profiler open (`%LOCALAPPDATA%\GameEngine\Logs\editor-*.log`); Xbox `player.log` host reports |

Access in-editor via the **Profiler Panel** (Window > Profiler) or programmatically via `Profiler.CurrentFPS`, `Profiler.FrameTimeMs`, etc.

---

## Networking

Terrain streaming (`.terrain.bin`, `TerrainStreamer`, LOD settings) is documented in **[05 — Terrain System](05_Terrain_System.md)**.

### Static API vs. Inspector components

The **Add Component → Networking** menu only lists **`NetworkIdentity`**, **`NetworkTransform`**, and **`NetworkAnimator`** (files under `Core/Component/Networking/`). Your screenshot of that folder is the **complete** set of networking **behaviors** shipped with the engine.

**`NetworkManager`** lives in `Core/Networking/NetworkManager.cs` — it is a **static** API, **not** a component you drop on a GameObject. You do **not** need another script in the Networking folder to run a server: call `NetworkManager.StartServer` / `Stop` / `Update` from your own code, or use the **Game View** / **Player View** loop (see **Game loop integration** below). **ServerHostController** and **MainMenuController** can start/stop the client or server and handle UI; they do not need to call `NetworkManager.Update` because **GameView** / **PlayerView** already do.

Companion types in `Core/Networking/` (also not Inspector components):

| Type | Role |
|------|------|
| **`NetworkGameplayRules`** | Static helpers: `IsAuthoritativePeer`, `IsRemoteProxy`, `IsLocallyControlledPlayer` — use in gameplay code to separate server simulation, client proxies, and local input. |
| **`NetworkWorldDiagnostics`** | `LogSharedWorldSnapshot()` — logs terrain/planet asset paths and seeds once per loaded scene while networking is active (compare server vs client logs to verify identical world data). Invoked automatically from `NetworkManager.Update` after a scene is present; resets when the scene is replaced or networking stops. |
| **`NetworkJoinFlow`** | `Host` / `Join` / `Leave` — start server or client, load play scene after connect, optional ready + reconnect claim. |
| **`LanDiscovery`** | UDP broadcast advertise / browse for LAN games (default discovery port **17777**). Not NAT/matchmaking. |
| **`NetworkLagCompensation`** | Server pose history + `TryGetRewoundPosition` for rewind-style hit checks (`Enabled` records each `Update`). |

### Game loop integration

`NetworkManager.Update()` must run **once per frame** while `NetworkManager.IsActive` so the transport can dequeue messages and run timeout/keepalive logic. The engine calls this automatically from:

- **`GameView.TickUpdate`** (editor play mode)
- **`PlayerView.TickUpdate`** (standalone **Engine.Player**)

If you add a **custom** host or client entry point without going through those views, call `NetworkManager.Update()` from your own main loop.

### NetworkManager (static)
| Feature | Description |
|---------|-------------|
| **Server/Client** | `StartServer` / `StartClient` |
| **Object Registry** | Tracks all `NetworkIdentity` objects. **`RegisterObject`** rejects a **duplicate `NetworkId`** (two different objects with the same ID) and logs an error. **`UnregisterObject`** removes only if the instance matches the registry entry (safe if registration failed). If **`NetworkId` is `0`** while networking is **active**, a **warning** is logged and an ID is auto-assigned — prefer **stable non-zero IDs** in the scene so every peer maps the same object. Auto-assigned IDs skip collisions with existing registry keys. |
| **State Broadcast** | Server pushes `NetworkIdentity` state (`SerializeState` / `DeserializeState`) ~20×/s via `BroadcastState`. **Clients** apply incoming state; the **server** ignores inbound `StateSync`. Optional **`ShouldReplicateToPeer(netId, peerId)`** filters which objects each client receives (per-peer sends). Built-in **`NetworkInterest.EnableDistanceFilter(radius)`** / **`EnableLayerFilter(mask)`** install that callback (per-object **`InterestRadius`**, **`AlwaysReplicate`**; observer = owned identity or **`SetPeerObserverPosition`**). Optional **`NetworkInterest.EnableClientVisibility()`** disables local proxies missing from the last interest-filtered sync. Optional **`OmitUnchangedStateInBroadcast`** skips objects whose serialized state is unchanged since the last tick (bandwidth saver; not true delta encoding). |
| **Ownership** | **`NetworkManager.ServerTransferOwnership(identity, peerId)`** (server) sets **`OwnerPeerId`**, sends reliable **Ownership** to clients, then a reliable state snapshot. **`NetworkGameplayRules.IsOwnedByLocalPeer`** helps gameplay scripts after transfer. |
| **Session / ready** | Server sends **Session Assign** (reconnect token, **`ExpectedSceneName`**, **`RequireClientReady`**) on connect. Clients call **`SendClientReady`**. Events: **`OnSessionAssigned`**, **`OnPeerReadyChanged`**, **`OnAllClientsReady`**. |
| **Reconnect grace** | **`ReconnectGraceSeconds`** keeps owned runtime spawns after disconnect; client **`SendReconnectClaim(token)`** (or **`SetPendingReconnectClaim`**) remaps ownership. Independent of immediate **`DespawnOwnedRuntimeSpawnsOnDisconnect`**. |
| **Sync vars** | **`NetworkSyncVars`** component — reliable dirty key/value replication (`int` / `float` / `bool` / `string`). Owner→server→all; late join gets a full snapshot. |
| **RPC System** | `RegisterRPC`, `SendRPC` / `SendRPCAll` |
| **Surface streaming** | **`SurfaceChunkRequest`** (client→server) and fragmented **`SurfaceChunkData`** (server→client) for large meshes/tiles. **`RequestSurfaceChunk`**, **`SendSurfaceChunkResponse`**, **`SurfaceChunkRequestHandler`**. Kinds: **`SurfaceKindPlanetChunk`**, **`SurfaceKindTerrainTile`**. Server attaches **`NetworkSurfaceDispatch`** in **`StartServer`**. |
| **Peer Management** | Connected peers and connect/disconnect events |
| **World fingerprint** | First `Update` after a scene has roots (while active) triggers **`NetworkWorldDiagnostics`** once per scene load — see table above. |
| **Runtime spawn** | **`RegisterSpawnPrefab(key, Func<GameObject>)`** registers a factory (do **not** add `NetworkIdentity` inside the factory). **`ServerSpawn(key, position, rotation, scale, ownerPeerId)`** (server only) allocates a **`NetworkId`**, sets **`OwnerPeerId`**, **`SceneService.Add`**, reliable **Spawn**, then **`BroadcastReliableStateSnapshotFor(netId)`** so clients get one guaranteed state packet. **`ServerDespawn(identity)`** notifies clients with **Despawn**. Prefab keys are capped (**`MaxSpawnPrefabKeyChars`**). Register the **same keys** on server and every client. **Late join:** server **re-sends all runtime spawns** to new peers. **`DespawnOwnedRuntimeSpawnsOnDisconnect`** optionally **`ServerDespawn`** runtime spawns whose **`OwnerPeerId`** matches a disconnecting client. |
| **Client input channel** | **`RegisterClientInputHandler`** (server) receives **`SendClientInputToServer`** payloads from clients (reliable). Encode your own binary format (e.g. axes, buttons). |

### NetworkTransport
Low-level UDP transport (used by `NetworkManager`):
- **Unreliable datagrams** — fast state updates (position, rotation)
- **Reliable messages** — RPCs and critical state changes (sequence + ACK, retransmission with deduplication/reordering, bounded RTT for latency stats; `TryParseDataPacket` length checks on decode)
- **Connection management** — connect / connect-ack handshake, explicit `MSG_DISCONNECT`, **last-seen tracking** on every inbound packet
- **Keepalive & idle timeout** — the **server** broadcasts `MSG_PING` on a short interval; clients reply with `MSG_PONG`. If a peer sends no traffic for the idle window (~12 seconds by default), the transport removes the peer and raises **`OnPeerDisconnected`**
- **Endpoint matching** — IPv4 and IPv4-mapped IPv6 endpoints are normalized so disconnect and routing stay consistent on loopback and dual-stack hosts
- **Dev simulation** — **`SimulatedIncomingPacketLossChance`** (0–1) randomly drops inbound payloads before delivery (stress testing on loopback; not latency simulation)

Standalone **Engine.Player** calls **`NetworkManager.Stop()`** when the game window closes so peers receive a best-effort disconnect when the process shuts down cleanly.

### Security, limits, and trust

| Mechanism | Description |
|-----------|-------------|
| **Role checks** | **Clients** ignore inbound **`ClientInput`** and **`SurfaceChunkRequest`**. **Servers** ignore inbound **`StateSync`**, **Spawn**, **Despawn**, **Ownership**, and **`SurfaceChunkData`** (only the server sends surface payloads). **Session** / **SyncVars** are role-checked inside their handlers. |
| **Rate limits** | Server inbound **RPC**, **ClientInput**, and **`SurfaceChunkRequest`** messages are capped per peer per second (`MaxRpcMessagesPerPeerPerSecond`, `MaxClientInputMessagesPerPeerPerSecond`, `MaxSurfaceChunkRequestsPerPeerPerSecond`). |
| **Payload caps** | RPC payloads max **`MaxRpcPayloadBytes`** (512 KiB); method names max **`MaxRpcMethodNameChars`**; client input max 1 MiB per message; assembled surface payloads max **`MaxSurfaceChunkAssembledBytes`** (fragmented **`SurfaceChunkData`**). |
| **Trust** | **LAN** assumes friendly peers. **Internet** games should use a platform/SDK for authentication, encryption, and NAT traversal — not provided in core. |

### State payload format (`NetworkIdentity`)

| Value | Meaning |
|-------|---------|
| **`StatePayloadFormatVersion = 1`** | Leading format byte + full floats + optional `NetworkTransform` tail. Still loadable. |
| **`StatePayloadFormatVersion = 2`** | Quantized `int16` transform components (smaller packets); must match on server and all clients. |
| **`StatePayloadFormatVersion = 3`** | **Default for new sessions:** delta flags + floats (only changed channels). v1/v2 remain loadable. |

### Headless / dedicated server

**CLI (Engine.Player):** pass **`--dedicated`** (alias **`--server`**) to skip Avalonia/OpenGL and run **`DedicatedServerHost`**:

```text
Engine.Player.exe --dedicated --port 7777 --scene Game --max-players 8 --secret mypass Data/build.json
```

| Flag | Meaning |
|------|---------|
| `--port` | UDP listen port (default 7777) |
| `--scene` | Gameplay scene name (loads via `NetworkJoinFlow.Host` when not already loaded) |
| `--secret` | Shared secret for **`NetworkSecurity`** |
| `--max-players` | Cap client peers (**`NetworkServerAdmin.MaxPlayers`**, 0 = unlimited) |
| `--ready` | Require client ready handshake |
| `--grace` | Reconnect grace seconds |
| `--no-lan` | Disable LAN advertise |
| `--lan-name` | LAN discovery display name |
| `--interest` | Enable distance interest at this radius |
| `--migrate` | Enable host-migration roster |
| `--tick` | Simulation tick Hz (default 60) |

Stdin commands while running: **`status`**, **`kick <peerId>`**, **`ban <peerId>`**, **`say <text>`**, **`quit`**.

**Code path:** same contract as editor play — **`NetworkManager.StartServer`**, simulation loop, **`NetworkManager.Update()`** each tick ( **`PlayerSimulation`** does this). **`DedicatedServerBootstrap`** (Standard Assets) auto-hosts from a scene without the Server Host UI.

**Admin:** **`NetworkServerAdmin`** / **`NetworkManager.MaxPlayers`**, **`KickPeer`**, **`BanPeer`**, IP ban list (CONNECT rejected when full or banned).

### Networking components (Inspector)
| Component | Purpose |
|-----------|---------|
| `NetworkIdentity` | Identifies a networked GameObject (required for any replicated object) |
| `NetworkTransform` | Synchronizes position/rotation/scale with interpolation |
| `NetworkAnimator` | Synchronizes animation state and parameters |
| `NetworkSyncVars` | Reliable key/value sync bag (`SetInt` / `SetFloat` / `SetBool` / `SetString`) |

### Client join → gameplay scene

**MainMenuController** (`Standard Assets/Code Examples/UI/MainMenuController.cs`):

1. **Join** calls `NetworkManager.StartClient(JoinHost, JoinPort)`.
2. If **`PlaySceneName`** is set (e.g. `Game`), the client subscribes once to **`NetworkManager.OnPlayerConnected`**. When the UDP handshake finishes (`CONNECT_ACK`), it calls **`SceneManager.LoadScene(PlaySceneName)`** so the menu scene is replaced **after** the connection exists. That avoids loading the level before the transport is ready and ensures **`NetworkIdentity`** / **`NetworkTransform`** on the loaded scene register while networking is active.

Set **`PlaySceneName`** to the **same** gameplay scene file name (without `.scene`) that the server uses, and give **`NetworkIdentity.NetworkId`** stable non-zero values in the scene so server and client map the same logical objects. **Scene-placed** objects still use fixed IDs; **runtime-spawned** objects get server-assigned IDs via **`ServerSpawn`**. See **`NetworkGameplayRules`** for authoritative vs client-local checks in gameplay scripts.

### World / save data vs. network transforms

| Mechanism | What it does |
|-----------|----------------|
| **`NetworkIdentity` + `BroadcastState`** | Replicates **transform** (and `NetworkTransform` extras) from server to clients. Does **not** ship full **Terrain** heightmaps or **PlanetTerrain** height/biome payloads. |
| **`Terrain`** | Persists height/splat/etc. under **`TerrainAssetPath`** (`.terrain.json` / `.terrain.bin`). See [05 — Terrain System](05_Terrain_System.md). Edits call **`Terrain.Save()`** / asset write on the machine that sculpted. |
| **`PlanetTerrain`** | Planet height and biome data live in **`.planet`** / linked assets; see [13 — Planet System](13_Planet_System.md). With **`StreamSurfaceFromServerWhenClient`**, clients **do not** run procedural chunk mesh generation — they request meshes from the server. |
| **`TerrainStreamer`** | With **`StreamTilesFromServerWhenClient`**, clients request tile heightmaps from the server instead of loading local **`TilesSubfolder`** files. Add **`NetworkIdentity`** on the streamer (and matching **`NetworkId`**) when multiple streamers exist. |
| **`SaveManager`** | Slot JSON saves **`ISaveable`** behaviors, their GameObject transforms, plus **`SceneName`**. Editor saves go to `{project}/Saves`. Standalone player saves go to `%LOCALAPPDATA%/<Company>/<Product>/Saves` (from Build Settings); saves in the old shared `%LOCALAPPDATA%/GameEngine/Saves` folder are copied there once. **`Load(slot)`** calls **`SceneManager.LoadScene`** when the saved scene differs, then applies data on **`SceneLoaded`**. Use **`LoadIntoCurrentScene`** to skip the scene change. Save files are versioned (`SaveManager.CurrentVersion`, upgrade steps via `SaveManager.Migrations.Register`), written atomically with a `.bak` fallback; **`DeleteSlot`** also removes the `.bak` and leftover temp files. Two saveables with the same `SaveId` produce a warning on save (only the last one would restore). **Runtime-spawned objects:** create them with **`SpawnTracked(prefabPath, pos, rot)`** (or **`TrackSpawned`**) and they are re-created on load; **`DestroyTracked`** / **`MarkDestroyed(saveId)`** records scene objects that were destroyed so loading removes them again. Untracked spawns are not saved. **`Terrain`** / **`PlanetTerrain`** voxel worlds are **not** serialized by SaveManager. |

For multiplayer, you can either treat **terrain/planet files** as shared level data (same files on every peer) **or** use **server streaming** (`StreamSurfaceFromServerWhenClient` / `StreamTilesFromServerWhenClient`) so only the host generates procedural surfaces. Use **network components** for objects that move or change at runtime. After connecting, check the log for **`[NetworkWorld]`** fingerprint lines — when streaming, the client log notes **`streamSurface=1`** / **`streamTiles=1`** for components that rely on the server.

### Standard Assets — server lobby & multiplayer samples

| Asset | Description |
|-------|-------------|
| `Standard Assets/UI/Server.scene` | Example server UI scene |
| `Standard Assets/Scenes/Main Menu.scene` | Menu template with Join/LAN lobby list + prev/next (`PreferLanDiscovery` on) |
| `Standard Assets/Code Examples/UI/ServerHostController.cs` | Starts/stops `NetworkManager`, optional scene / save slot, LAN, max players, log console |
| `Standard Assets/Code Examples/UI/MainMenuController.cs` | Play / Join / LAN lobby list (`Lobby List` + prev/next) via `LanDiscovery` |
| `Standard Assets/Code Examples/Networking/DedicatedServerBootstrap.cs` | Drop-on-scene auto-host (no Server Host canvas) |
| `Standard Assets/Code Examples/Networking/NetworkPlayerSpawner.cs` | Server spawns owned player prefabs on connect/ready |
| `Standard Assets/Code Examples/Networking/NetworkChatHud.cs` | Chat log + input wired to `NetworkChat` |
| `Standard Assets/Code Examples/Networking/NetworkedHealth.cs` | Server HP via `NetworkSyncVars` (`hp` / `maxHp`) |
| `Standard Assets/Prefabs/Networking/DedicatedServer.prefab` | Bootstrap host (drag into gameplay/server scene) |
| `Standard Assets/Prefabs/Networking/NetworkPlayerSpawner.prefab` | Spawner wired to `NetworkPlayer.prefab` |
| `Standard Assets/Prefabs/Networking/NetworkPlayer.prefab` | Spawn avatar (no `NetworkIdentity` — added by `ServerSpawn`) |
| `Standard Assets/Prefabs/Networking/NetworkChatHud.prefab` | Overlay chat canvas + input |

See [Components Reference — Networking components](03_Components_Reference.md#networking-components) for full property details.

**Built-in (extend for production):** client prediction (`NetworkTransform.EnableClientPrediction`), state format **v3** deltas, AOI enter/leave (`NetworkInterest.EnableAoiEnterLeave`), **`NetworkSecurity`** shared-secret auth + AES-GCM payloads, **`NetworkRelayServer`** / `StartClientViaRelay` (host+1; set **`NetworkNat.PlatformRelayConnect`** for Steam/EOS), **`NetworkHostMigration`**, **`NetworkChat`** text (voice stub only — **`NetworkVoice`**), **`DedicatedServerHost`** / **`--dedicated`**, **`NetworkServerAdmin`** kick/ban/max players.

**Still not included:** matchmaking, full ICE/TURN, platform identity, production voice mixers, deterministic rollback.

---

## SceneManager — Runtime Scene Loading

The `SceneManager` provides a script-accessible API for loading scenes at runtime (e.g., main menu → gameplay transitions). Scene loads are **deferred to the next frame** to avoid mutating the scene tree during iteration.

| API | Description |
|-----|-------------|
| `SceneManager.LoadScene(name)` | Queue a scene by name (looks in `Scenes/` folder) |
| `SceneManager.LoadSceneAsync(name)` | Parse on a worker thread, then activate on the main thread. The built-in **LoadingScreen** overlay tracks `Progress`. |
| `SceneManager.LoadScene(name, Additive)` | Load additively; editor Project context **Load Additive** / **Unload Additive** |
| `SceneManager.LoadSceneByPath(path)` | Queue a scene by file path |
| `SceneManager.CurrentSceneName` | Name of the currently loaded scene (read-only) |
| `SceneManager.HasPendingLoad` | `true` if a load is queued but not yet processed |
| `SceneManager.SceneLoaded` | `Action<string>` event fired after a scene finishes loading |

**Load sequence:**
1. `OnDestroy()` is called on all behaviors in the current scene
2. Audio, physics, and UI registries are cleared
3. The new `.scene` file is loaded via `SceneService.LoadFromFile()`
4. Caches are rebuilt; `Awake()` and `Start()` are called on new behaviors
5. `SceneManager.SceneLoaded` event fires with the scene name

**Planet-heavy scenes:** surface baking and vegetation import may finish shortly after the scene is active so loading stays responsive. See [Planet System — Scene View LOD](13_Planet_System.md#scene-view-lod-play-lod-and-editor-brushes).

### SceneQuery — Runtime Scene Search

The `SceneQuery` class provides utilities for finding objects in the scene hierarchy from scripts:

| Method | Description |
|--------|-------------|
| `SceneQuery.FindBehaviors<T>()` | Returns all enabled behaviors of type `T` across the scene |
| `SceneQuery.FindByName(name)` | Returns the first `GameObject` matching the name (depth-first, **case-insensitive** by default; overload accepts explicit `StringComparison`) |
| `SceneQuery.FindByPath(path)` | Finds a `GameObject` by `/`-separated path (e.g., `"Player/RightHand/Weapon"`) |
