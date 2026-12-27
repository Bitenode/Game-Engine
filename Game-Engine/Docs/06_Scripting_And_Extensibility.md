# Game Engine — Scripting and Extensibility

## Visual Blueprints

**Visual Blueprints** are JSON **`.blueprint`** graphs ( exec + typed data pins) edited in **Window → New Blueprint Tab**. Add the **Visual Blueprint** component (**Scripting** category) to a GameObject and set **Blueprint Asset Path** (e.g. `Assets/Blueprints/MyGraph.blueprint`, or a shipped starter such as `Assets/Standard Assets/Blueprints/Starter_BeginPlay.blueprint`). Graphs run **Begin Play** once and optionally **Tick** every frame; they support typed variables, functions, branching, delays, loops, input / trigger events, scene actions, **reflection**, and **EventBus** messages (`BlueprintMessageEvent`). Version-1 string-map graphs still load. Ten starter graphs and a demo scene ship under **`Standard Assets/Blueprints/`** and **`Standard Assets/Scenes/Blueprint Demos.scene`** — see [14 — Visual Blueprints](14_Visual_Blueprints.md#shipped-starter-graphs-standard-assets).

- **Authoring:** typed pins, My Blueprint variables/functions, Validate, Insert / right-click search palette.  
- **Docs:** [14 — Visual Blueprints](14_Visual_Blueprints.md) (pins, nodes, reflect, tips).  
- **Editor panel:** [Editor Guide — Blueprint panel](02_Editor_Guide.md#blueprint-panel).

C# scripts can subscribe to `BlueprintMessageEvent` and continue to own heavy logic; blueprints are ideal for level scripting and designer-facing tweaking without recompilation.

---

## Editor background jobs (`EditorJobs`)

Heavy CPU work (for example model import or large file preparation) can freeze the editor if it runs on the UI thread. The engine provides **`Game_Engine.Core.Editor.EditorJobs`** (wrapping **`EditorJobScheduler`**) for editor code and hot-reload editor scripts:

| API | Purpose |
|-----|--------|
| `EditorJobs.RunCpuAsync(ct => …)` | Run CPU-bound work on the thread pool. At most **two** heavy jobs run at once; pass a `CancellationToken` and honor it inside the callback for cooperative cancel. |
| `EditorJobs.PostToUi(action, priority?)` | Queue work on the UI dispatcher without waiting (priority uses `EditorUiPostPriority`, not Avalonia types). |
| `EditorJobs.InvokeOnUiAsync(action, priority?)` | `await` UI-thread execution of an `Action`. |
| `EditorJobs.RunOnUiAsync(() => …)` | Same for a function that returns a value. |

**Thread rules:** Inside `RunCpuAsync`, do **not** mutate the scene graph, `GameObject` hierarchies, selection, or any OpenGL or control state. Use that phase only for computation, parsing, or other thread-safe IO. When you have a result, call **`InvokeOnUiAsync`** or **`PostToUi`** to attach objects, call `SceneService.NotifyChanged()`, update the inspector, or log to the editor console. Play mode and **`Behavior` lifecycle methods** stay single-threaded unless the engine is redesigned for that.

**Scope:** This improves responsiveness for CPU spikes; it does **not** by itself move **`SceneView` / `GameView`** compositing off the UI thread (that would need a separate rendering architecture).

**Built-in usage:** The Hierarchy panel’s **Import model** command runs `ModelImporter.ImportModel` via **`EditorJobScheduler.RunAsync`**, then parents the result and updates selection on the UI thread (`InvokeOnUiAsync`). **`MainWindow`** attaches the Avalonia dispatcher on **`Opened`** (`EditorJobScheduler.AttachDispatcher(Dispatcher.UIThread)`).

---

## C# Scripting

### Writing a Script
Scripts are standard C# files placed in the project's `Assets/` or `Packages/` folders. They inherit from `Behavior` and override lifecycle methods to add game logic to GameObjects.

```csharp
using Game_Engine.Core;
using System.Numerics;

public class Spinner : Behavior
{
    [Persist] public float Speed { get; set; } = 90f;

    public override void Update()
    {
        var rot = gameObject.Transform.Rotation;
        rot.Y += Speed * Time.DeltaTime;
        gameObject.Transform.Rotation = rot;
    }
}
```

### Lifecycle Methods

| Method | When Called | Frequency |
|--------|------------|-----------|
| `Awake()` | When the component is first created during play mode | Once |
| `Start()` | Before the first Update call | Once |
| `Update()` | Every frame during play mode | Per frame |
| `FixedUpdate()` | At fixed time intervals (physics simulation) | Fixed timestep |
| `LateUpdate()` | After all Update calls finish for the frame | Per frame |
| `OnEnable()` | When the component is enabled or first attached | Each enable |
| `OnDisable()` | When the component is disabled or detached | Each disable |
| `OnDestroy()` | When the component is removed or scene unloads | Once |
| `PostDeserialize()` | After scene deserialization is complete | Once (on load) |

**Tick dispatch:** The engine inspects each `Behavior` type once and only calls `Update`, `LateUpdate`, or `FixedUpdate` when that type overrides the base virtual (empty overrides are skipped). This keeps planet-heavy scenes from paying for no-op script ticks.

**Lifecycle order during play mode:**
```
Awake() → OnEnable() → Start() → [Update() → FixedUpdate() → LateUpdate()] loop → OnDisable() → OnDestroy()
```

**Internal wrappers:** Each lifecycle method has an internal wrapper (`__Awake()`, `__Start()`, etc.) that handles lifecycle state tracking and the `LogLifecycle` debug feature.

**Objects created during play** (`AddComponent`, `Instantiate`, prefabs, `AddChild`, additive loads) get the same order in the editor and the player. `Awake()` and `OnEnable()` run immediately when the component lands on an active object in the scene. On an object that is not in the scene yet (`new GameObject(...)` before `AddChild` / `SceneService.Add`), both wait until it is attached. `Start()` runs before the object's first `Update()` (or first `FixedUpdate()`, whichever comes first). You no longer call `__Awake()` / `__Start()` yourself. Components added to an inactive object, or added disabled, wait: `Awake` runs when the object first becomes active, and `Start` when the component is first enabled.

**Active in hierarchy:** `OnEnable()` / `OnDisable()` follow `IsActiveAndEnabled`. They fire when the component's `Enabled` changes, and also when its GameObject or any ancestor is activated or deactivated (`SetActive`). They never fire twice in a row. `RemoveBehavior` and `Destroy` call `OnDisable()` (if enabled) and then `OnDestroy()`. `Destroy(go)` tears down the whole subtree immediately, and `Destroy(go, seconds)` waits that much scaled game time first.

### Coroutines and delayed calls

`Behavior.StartCoroutine(IEnumerator)` runs a method that can suspend itself with `yield return`. The coroutine runs immediately until its first `yield`, then resumes from the play loop (editor Game View and Engine.Player alike). Add `using System.Collections;` to your script — project scripts compile without implicit usings.

```csharp
using System.Collections;
using Game_Engine.Core;

public class DoorTimer : Behavior
{
    public override void Start() => StartCoroutine(OpenThenClose());

    IEnumerator OpenThenClose()
    {
        LogInfo("Opening");
        yield return new WaitForSeconds(2f);          // scaled time
        yield return new WaitUntil(() => Time.time > 5f);
        yield return Slide(1.5f);                     // nested IEnumerator
        LogInfo("Closed");
    }

    IEnumerator Slide(float seconds)
    {
        float t = 0f;
        while (t < seconds) { t += Time.deltaTime; yield return null; }
    }
}
```

| Yield value | Resumes |
|-------------|---------|
| `null` | Next frame, after every `Update()` |
| `new WaitForSeconds(s)` | After `s` **scaled** seconds — frozen while `Time.paused` or `Time.timeScale == 0` |
| `new WaitForSecondsRealtime(s)` | After `s` unscaled seconds |
| `new WaitForFixedUpdate()` | After the next `FixedUpdate` step (not while physics is frozen) |
| `new WaitForEndOfFrame()` | After every `LateUpdate()` this frame |
| `new WaitUntil(() => cond)` / `new WaitWhile(() => cond)` | When the predicate becomes true / false (checked once per frame) |
| another `Coroutine` (returned by `StartCoroutine`) | When that coroutine finishes |
| an `IEnumerator` | Runs it as a nested coroutine, then continues |

Subclass `CustomYieldInstruction` (override `keepWaiting`) for your own waits.

- `StopCoroutine(Coroutine)`, `StopCoroutine(IEnumerator)`, `StopAllCoroutines()`; `StartCoroutine("MethodName")` also works for parameterless `IEnumerator` methods.
- Coroutines stop automatically when the component is disabled or destroyed, or when its GameObject becomes inactive. Play/Stop and scene loads clear everything.
- `Invoke("Method", delay)` / `Invoke(Action, delay)`, `InvokeRepeating("Method", delay, rate)`, `CancelInvoke()` / `CancelInvoke("Method")`, `IsInvoking(...)`. Invoke timers use scaled time and skip calls while the component is disabled.
- Frame order: `Update()` → coroutines (`null`, time waits, `WaitUntil`) and Invoke timers → `LateUpdate()` → `WaitForEndOfFrame`. Fixed step: physics → `FixedUpdate()` → `WaitForFixedUpdate`.

### Persistence
Mark properties with `[Persist]` to have them automatically saved and loaded with the scene:

```csharp
[Persist] public float Speed { get; set; } = 5f;
[Persist] public string Label { get; set; } = "Default";
[Persist] public bool Active { get; set; } = true;
[Persist] public int Count { get; set; } = 10;
[Persist] public Vector3 Offset { get; set; } = Vector3.Zero;
[Persist] public Color Tint { get; set; } = Color.White;
```

**Supported persisted types:**
| Type | Serialization Format | Example |
|------|---------------------|---------|
| `string` | JSON string | `"Hello"` |
| `int` | JSON number | `42` |
| `float` | JSON number | `3.14` |
| `bool` | JSON boolean | `true` |
| `Vector3` | JSON array | `[1.0, 2.0, 3.0]` |
| `Color` | Hex string | `"#FF0000FF"` |
| `enum` | String name | `"Directional"` |
| `List<T>` | JSON array | `[1, 2, 3]` |
| `float[]` | JSON array | `[0.0, 0.5, 1.0]` |

**Renaming without losing data:**

```csharp
// The class used to be MyGame.Old.EnemyBrain: scenes and prefabs that name it load as this type.
[MovedFrom("MyGame.Old.EnemyBrain")]
public class EnemyAI : Behavior
{
    // Saved files that still use "speed" or "moveSpeed" fill this property.
    [Persist, FormerlySerializedAs("speed"), FormerlySerializedAs("moveSpeed")]
    public float WalkSpeed { get; set; } = 3f;
}
```

`[MovedFrom]` takes the old full type name (namespace + class, no assembly). A saved key that no property claims is logged once per component type and dropped on the next save. A component whose type cannot be found at all loads as a **Missing script** placeholder that keeps the type name and data and writes them back unchanged, and is replaced by the real component as soon as the script compiles again.

### Required Components
Use `[Require]` to declare component dependencies. Missing components are auto-added when your component is attached to a GameObject:

```csharp
[Require(typeof(MeshFilter))]
[Require(typeof(MeshRenderer))]
public class MyVisualBehavior : Behavior
{
    // MeshFilter and MeshRenderer are guaranteed to exist
    // on the same GameObject
}
```

When `EnsureDependenciesNow()` runs (automatically on attach), any missing required components are created and added. If a required `MeshFilter` is added and has no mesh, a default cube mesh is created.

### Inspector-wired events (EngineEvent)
Buttons (**On Click Event**), Toggles (**On Value Changed Event**, bool), Sliders (float), Dropdowns (**On Selection Changed Event**, int), Input Fields (**On Value Changed / On End Edit Event**, string) and Trigger Volumes (**On Enter/Exit Event**, GameObject) show event lists in the Inspector.

- **+ Add listener** → drag a target GameObject into the slot → choose a function → set the argument. Functions are public `void` methods with no parameter or one `bool/int/float/string/GameObject` parameter on any component of the target, plus `GameObject.Enabled/Name/Tag/Layer`. Functions marked "(value)" receive the event's own value instead of a fixed argument.
- Listener edits are undoable and saved with the scene. Targets are stored by hierarchy path, so renaming or reparenting a target breaks the link. Prefab overrides of event fields are not applied.
- The existing C# events (`OnClick`, `OnValueChanged`, …) still fire alongside.

In your own scripts:
```csharp
using Game_Engine.Core.Events;

[Persist] public EngineEvent OnOpened { get; set; } = new();
[Persist] public EngineEvent<float> OnDamaged { get; set; } = new();

void Open() { OnOpened.Invoke(); OnDamaged.Invoke(12.5f); }
// Code listeners: OnOpened.AddListener(() => ...); RemoveListener / RemoveAllListeners
```

### Data assets
`DataAsset` is a base class for designer-editable data saved as JSON `.asset` files (with a `$type` field).

```csharp
using Game_Engine.Core.Data;

public class ItemData : DataAsset
{
    public string DisplayName { get; set; } = "";
    public int Price { get; set; }
}
```

- Create: Project panel **+** → Create → **New Data Asset…** (type picker includes compiled scripts). Edit in the Inspector; changes save immediately and are undoable.
- Reference from components with `[Persist, AssetPath(".asset")] public string ItemPath { get; set; }` or a typed `[Persist] public ItemData Item { get; set; }` (stored as the asset path, so the asset must be saved).
- Load with `DataAsset.Load<ItemData>("Assets/Data/Sword.asset")`. Loads are cached; when the file changes it is re-read into the same instance. `.asset` files ship in builds automatically.
- Sample: `Standard Assets/Code Examples/Data/SampleItemData.cs` and `Standard Assets/Data/Sample Sword.asset`.

### Localization
- String tables are `*.strings.csv` (`key,en,fr,…`) or `*.strings.json` files anywhere under Assets.
- `Localization.Get("menu.play")` tries the current language, then the default language, then returns the key. `Localization.Format(key, args)` and `TryGet` are also available.
- `Localization.CurrentLanguage = "fr"` raises `LanguageChanged` and remembers the player's choice (per-user prefs). `CycleLanguage()` steps through `AvailableLanguages`.
- Project default language is stored in `Assets/Localization/localization.settings.json` (under Assets so it ships with builds). Set it by selecting a string table in the Project panel and changing **Default language** in the Inspector; the table Inspector also has a preview language and an editable key/language grid (grid edits save immediately and are not undoable; saving drops `#` comment rows in CSV).
- UI: add **LocalizedText** (Key, Fallback) next to a `UIText`.
- Sample: `Standard Assets/Localization/MainMenu.strings.csv` (English/French). The Main Menu sample switches language with **L**.

### Accessing Engine APIs

#### GameObject and Transform
```csharp
// Current game object
gameObject.Name                     // Get/set the object's name
gameObject.Transform.Position       // World position (Vector3)
gameObject.Transform.Rotation       // Euler rotation in degrees (Vector3)
gameObject.Transform.Scale          // Scale factor (Vector3)
gameObject.Children                 // ObservableCollection<GameObject>
gameObject.Parent                   // Parent GameObject (or null)
```

#### Component Access
```csharp
// Find components on the same GameObject
var cam = GetComponent<Camera>();                    // Returns null if not found
var renderer = GetComponentRequired<MeshRenderer>(); // Throws if not found
var filter = GetOrAddComponent<MeshFilter>();         // Creates if not found
bool hasMesh = HasComponent<MeshFilter>();            // Check existence
```

#### Input System (Play Mode Only)
```csharp
// Axes (keyboard + left stick + D-pad). Query by name so remapping works.
float h = Input.GetAxis("Horizontal");
float v = Input.GetAxis("Vertical");

// Look: mouse delta plus right stick (see GamepadLookSensitivity)
float lookX = Input.GetAxis("Mouse X");
float lookY = Input.GetAxis("Mouse Y");

// World vs UI input — menus/inventory set Input.WorldInputEnabled = false
// so look and world clicks stop while the cursor interacts with UI.
if (!Input.WorldInputEnabled) return;

// Actions (keys, mouse, and gamepad — use these instead of raw KeyCode)
bool jumpDown = Input.GetActionDown("Jump");     // Space or gamepad A
bool sprinting = Input.GetAction("Sprint");      // Shift, L3, or LB
bool fired = Input.GetActionDown("Fire1");       // LMB, RB, or RT
bool use = Input.GetActionDown("Interact");      // E or X
bool crouch = Input.GetAction("Crouch");         // Ctrl or B

// Raw devices (avoid in gameplay if the action map can express it)
bool wHeld = Input.GetKey(KeyCode.W);
bool aDown = Input.GetGamepadButtonDown(GamepadButton.A);
int pads = Input.ConnectedGamepadCount;

// Mouse wheel (positive = scroll up). Game View and PlayerView feed this each frame.
float scroll = Input.MouseScrollY;
```

##### Local multiplayer (per-player gamepads)

The queries above merge every device. Pass a player index (0–3, one pad slot each) to read a single player:

```csharp
int pads = Gamepad.Count;                              // connected pads
GamepadState s = Gamepad.Get(1);                       // raw snapshot of pad slot 1
bool p2Jump = Input.GetActionDown("Jump", 1);          // pad 1's bound buttons only
float p2Move = Input.GetAxis("Horizontal", 1);         // pad 1 stick / D-pad, smoothed per player
bool a = Input.GetGamepadButton(GamepadButton.A, 1);
float lt = Input.GetGamepadAxis(GamepadAxis.LeftTrigger, 1);
Input.KeyboardMousePlayer = 0;                         // which player also gets keyboard + mouse (−1 = none)
```

##### Touch

Engine.Player (desktop touch screens and Android) and the editor Game View feed touches each frame.

```csharp
for (int i = 0; i < Input.TouchCount; i++)
{
    Touch t = Input.GetTouch(i);   // FingerId, Position (viewport px, Y down), DeltaPosition, Phase, TapCount
    if (t.Phase == TouchPhase.Began && t.TapCount == 2) LogInfo("double tap");
}
Input.SimulateMouseWithTouches = true;   // default: first finger also drives the mouse (left button + position)
```

A tap that begins and ends between two frames still reports `Began` one frame and `Ended` the next. Custom hosts call `Input.FeedTouch(fingerId, x, y, TouchPhase.Began/Moved/Ended/Canceled)`.

##### Action maps

Every action and axis belongs to a map (default `"Gameplay"`). A disabled map makes its actions and axes report nothing, so a pause menu can silence gameplay controls while a `"UI"` map keeps working:

```csharp
Input.SetActionMap("Pause", "UI");      // also editable via ActionBindingInfo.Map / AxisBindingInfo.Map
Input.DisableActionMap("Gameplay");
Input.EnableActionMap("Gameplay");
bool on = Input.IsActionMapEnabled("Gameplay");
```

The map is saved as `"map"` in `ProjectSettings/input.bindings.json`; older files without it load into `"Gameplay"`. `Input.ClearAll()` re-enables all maps.

##### Runtime rebinding

`InputRebinder` lets players remap controls. Rebinds are stored as **overrides** on top of the project bindings and saved per game to `input_bindings.json` — in a built game next to its saves under `%LOCALAPPDATA%/<Company>/<Product>/` (from `build.json`), in the editor under `%AppData%/GameEngine/<project name>/` — and loaded automatically the first frame a project is active. Project bindings in `ProjectSettings/input.bindings.json` are never modified by rebinding.

```csharp
InputRebinder.StartListening("Jump", slot: 0, r =>
{
    if (r.Completed) LogInfo($"Jump is now {r.Kind}: {r.Key} {r.Mouse} {r.Button}");
    // r.Outcome == RebindOutcome.Canceled when the player pressed Escape (InputRebinder.CancelKey)
});
InputRebinder.StartListeningAxis("Horizontal", positive: true, slot: 0, callback: null);
bool waiting = InputRebinder.IsListening;
InputRebinder.Cancel();
InputRebinder.ResetActionOverride("Jump");   // back to the project binding
InputRebinder.ResetAllOverrides();
var effective = Input.GetEffectiveActionInfo("Jump");   // binding after overrides
```

While listening (and until the captured control is released) actions report not pressed and UI navigation pauses. `slot` picks which entry of the device list is replaced (past the end appends); the same control is removed from other slots. Limit devices with `RebindDevices.Keyboard | RebindDevices.Mouse | RebindDevices.Gamepad`. Set `InputRebinder.OverridesPathResolver` for a custom location, `AutoSave` / `AutoLoad` to manage the file yourself (`SaveOverrides()` / `LoadOverrides()`).

#### Time
```csharp
float dt = Time.deltaTime;           // Scaled seconds since last frame (0 when paused)
float udt = Time.unscaledDeltaTime;  // Wall-clock seconds since last frame
float t = Time.time;                 // Scaled seconds since play started
float ut = Time.unscaledTime;        // Unscaled seconds since play started
float ft = Time.fixedTime;           // Fixed timestep clock
Time.timeScale = 0.5f;               // Slow motion (clamped ≥ 0)
Time.paused = true;                  // Freeze scaled clocks and skip FixedUpdate
```

#### Logging
```csharp
// Instance methods (from Behavior)
LogInfo("General information");
LogWarning("Something to watch");
LogError("Something broke");
LogSuccess("Operation completed");
LogDebug("Debug details");

// Global static methods
Log.Info("Global info message");
Log.Warning("Global warning");
Log.Error("Global error");
Log.Success("Global success");
Log.Debug("Global debug");
```

#### Scene Management
```csharp
// Access scene objects
SceneService.Root           // ObservableCollection<GameObject> of top-level objects
SceneService.Add(go);       // Add a GameObject to the root
SceneService.Remove(go);    // Remove a GameObject from the root

// Create objects
var go = new GameObject("MyObject");
go.AddBehavior<MeshFilter>();
go.AddBehavior<MeshRenderer>();
SceneService.Add(go);

// Hierarchy manipulation
parent.AddChild(child);     // Set parent-child relationship
child.RemoveFromParent();   // Detach from parent
```

#### Physics (Play Mode)
```csharp
// Raycasting
if (Physics.Raycast(origin, direction, out var hit, maxDistance))
{
    // hit contains collision information
}

// Overlap queries
var colliders = Physics.OverlapSphere(center, radius);

// Gravity
Vector3 gravity = Physics.Gravity; // Default: (0, -9.81, 0)
```

#### Asteroid mining
```csharp
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;

if (Physics.Raycast(origin, direction, out var hit, maxDistance)
    && hit.GameObject?.GetComponent<Asteroid>() is Asteroid rock)
{
    AsteroidMineResult mined = rock.TryMineWorld(hit.Point, 1);
    if (mined.MinedAnything)
    {
        // mined.OreId and mined.Amount are what the game receives.
        // mined.Remaining is what is left of that ore.
    }
}
```

`TryMine(oreId, amount)` takes a named ore. `Mine(amount)` takes the ore with the most units left. Subscribe to `rock.Mined` to hear every successful removal.

---

## Compiling Scripts

### Automatic compile (no Script Editor required)

Project scripts compile automatically when:

1. **Project open / create / recent** — after `project.json` loads, if any `.cs` under `Assets/` or `Packages/` is newer than the newest `Builds/EditorScripts/EditorScripts_*.dll` (`ScriptCompiler.AreEditorScriptsStale()`)
2. **Press Play** — when entering Play from **Stop**, or whenever scripts are stale, compile runs before the play snapshot so `Behavior` types match the files on disk

The open path is **async** (UI stays responsive). Manual compile is still available from the Script Editor (**Build All**, **Ctrl+Shift+B**) or the command palette (**Ctrl+Shift+A** → **Scripts: Compile and Reload Extensions**).

If you **open a project and press Play immediately**, wait until the first script compile finishes (console / compile dialog) so Play rematerializes from the new `EditorScripts_*.dll`. Pressing Play while compile is still running can start one frame on the previous DLL until the async compile completes.

**Compile failures:** If Roslyn reports errors, the editor shows a **Script compile failed** dialog with the full compiler output. **Play is cancelled** until you fix and recompile. On **project open**, a failed compile does **not** skip scene load — the last good `EditorScripts_*.dll` stays active and the last scene still opens, then the error dialog appears.

### Built-In Script Editor
1. Double-click a `.cs` file in the Project Panel to open it in the Script Editor
2. Edit the code (syntax highlighting for C# is provided)
3. Click **Build All** in the Script Editor toolbar (or press **Ctrl+Shift+B**) to compile all project scripts

### Compilation Process
1. All `.cs` files from `Assets/` and `Packages/` directories are collected
2. **Roslyn** (`Microsoft.CodeAnalysis.CSharp` v5.9.0) compiles them into a DLL
3. The output DLL is saved as `Builds/EditorScripts/EditorScripts_<timestamp>.dll`
4. The assembly is loaded into a **collectible `AssemblyLoadContext`** (allows unloading)
5. New `Behavior` types are discovered and added to the "Add Component" dropdown
6. New `EditorExtension` types are discovered and their `Contribute()` methods are called
7. The previous assembly's `AssemblyLoadContext` is **retired** (kept alive until scene instances are remapped) via `ScriptTypeReload.RetireLoadContext`
8. `ScriptTypeReload.NoteCompiled` tracks the newest assembly; scene deserialization and the Inspector resolve types through `ScriptTypeReload.TryResolveLatestType`

### Script type reload (`ScriptTypeReload`)

After compile, scene objects may still hold instances from an older `EditorScripts_*` assembly. **`ScriptTypeReload`** keeps Play mode on the newest DLL:

| API / flag | Role |
|------------|------|
| `EnsureLatestLoaded()` | Loads the newest on-disk `EditorScripts_*.dll` (Play and scene load call this) |
| `MigrateScene()` | Remaps existing `Behavior` instances to the latest type (copies public properties and `[Persist]` fields) |
| `RematerializeScene()` | Forces fresh instances from the latest types without reloading the scene file (used when entering Play after compile) |
| `NeedsFreshPlay` | Set after compile or Stop; next Play discards the play snapshot and rebuilds script instances |

**Play workflow:** Stop → compile (if needed) → Play calls `RematerializeScene()` so `Start()` / HUD scripts run from the new assembly. Inspector type resolution and `SceneSerialization` also prefer the latest EditorScripts type over stale AppDomain copies.

### Error Handling
Compilation errors appear in the **Console Panel** with:
- File path (project-relative)
- Line number and column
- Error code (e.g., CS0103)
- Error message

Fix the errors in the Script Editor and recompile.

### Which scripts are compiled
- Copies of the same script (for example a Standard Assets sample copied into `Assets/Scripts`) are detected by the **fully-qualified types** they declare, not by file name: the copy under `Scripts/` wins over other folders, and Standard Assets comes last. Two `Mover.cs` files in different namespaces both compile.
- **Player builds** leave out editor-only scripts: known editor folders (`Custom Menus`, `Scene Tools`, `Project Tools`, `Batch Tools`), file names containing `EditorExtension`, and scripts whose syntax tree uses an editor namespace (`Game_Engine.Core.Editor`, `.Extensibility`, `.UIX`, `.EditorWindows`, `Game_Engine.Views`) in a `using`, a qualified name or a namespace declaration, or derive from an editor extension type. Comments and strings do not count. The build log lists the excluded files as a warning.
- **Player API check:** after `GameScripts.dll` is built, the scripts are compiled again against the player's `Engine.Player.dll` (which leaves out editor code behind `#if !PLAYER`). Use of editor-only engine API is then a build error naming the file and line, rather than a type-load failure in the shipped game. Wrap such code in `#if !PLAYER` or move it into an editor extension.
- In **Restricted Mode** (untrusted project, see [EditorScripts_Trust](EditorScripts_Trust.md)) nothing is compiled or loaded until you run **Project: Trust Project**.

### References
The compiled scripts automatically have access to:
- The engine assembly (all engine types: `Behavior`, `GameObject`, `Input`, `Time`, etc.)
- `System.Numerics` (for `Vector2`, `Vector3`, `Matrix4x4`, etc.)
- Standard .NET libraries

---

## Editor Extensions

Extensions add custom menus and commands to the editor without modifying engine source code.

### Workflow

1. Place a class that inherits `EditorExtension` in `Assets/` or `Packages/` (for example copy [`MinimalEditorExtensionSample.cs`](../Standard%20Assets/Code%20Examples/Custom%20Menu's/MinimalEditorExtensionSample.cs) from Standard Assets).
2. **Compile** scripts (Script Editor **Build All** / **Ctrl+Shift+B**, or command palette **Scripts: Compile and Reload Extensions**). Roslyn emits `Builds/EditorScripts/EditorScripts_<timestamp>.dll`.
3. The editor loads the **newest** `EditorScripts_*.dll` from `Builds/EditorScripts/` and calls `Contribute` on each discovered `EditorExtension` (`ExtensionService.RefreshFromEditorScriptsFolder`).
4. Register each action with **`CommandRegistry.Register`**, then wire menu items with **`MenuBuilder.Command(header, commandId)`** (menus invoke commands by ID).

### Creating an Extension

```csharp
using Game_Engine.Core;
using Game_Engine.Core.Extensibility;

public class MyExtension : EditorExtension
{
    public override void Contribute(EditorUI ui)
    {
        CommandRegistry.Register("myext.hello", "Say Hello", () =>
        {
            Log.Info("Hello from extension!");
        });

        CommandRegistry.Register("myext.count", "Count root objects", () =>
        {
            int count = SceneService.Root?.Count ?? 0;
            Log.Info($"Scene has {count} root objects");
        });

        ui.Menu("Tools")
            .Submenu("My Tools")
                .Command("Say Hello", "myext.hello")
                .Separator()
                .Command("Count root objects", "myext.count")
            .EndSubmenu();
    }
}
```

### Extension API

#### EditorUI
| Method | Description |
|--------|-------------|
| `Menu(title)` | Start (or continue) a top-level menu with the given title (e.g. `"Tools"`) |

#### MenuBuilder
| Method | Description |
|--------|-------------|
| `Submenu(header)` | Open a nested sub-menu |
| `EndSubmenu()` | Close the current sub-menu |
| `Separator()` | Visual divider |
| `Command(header, commandId)` | Leaf item; runs `CommandRegistry.TryGet(commandId)` on click |
| `Toggle<TBehavior>(header, boolProperty)` | Toggle a bool on the selected behavior (reflection) |
| `Invoke<TBehavior>(header, methodName)` | Call a parameterless method on the selected behavior |

### Menu Model
Menus are represented as a tree structure using `MenuNode`:

| MenuNodeKind | Description |
|--------------|-------------|
| `Separator` | Visual divider between menu items |
| `Menu` | Container for sub-items (sub-menu) |
| `Item` | Clickable leaf item with an action |

**Action kinds:**
- **Command** — executes a registered command by ID
- **Toggle** — toggles a boolean property on the selected object's behavior (reflection-based)
- **Invoke** — calls a method on the selected object's behavior (reflection-based)

### Extension Loading
1. When a project is open and **`Builds/EditorScripts/`** exists, the editor loads hot `EditorScripts_*.dll` files on **project open** and after **Scripts: Compile** (same code path via `ExtensionService.RefreshForCurrentProject()`). If that folder is missing, only extensions already in the **AppDomain** are used (for example Standard Assets types compiled into the editor).
2. Any class inheriting from `EditorExtension` in each loaded assembly is instantiated (if the same full type name appears in more than one DLL, **the last loaded assembly wins**).
3. Its `Contribute()` method is called with an `EditorUI` instance.
4. Extension menus are appended to the main menu bar.
5. Menus are rebuilt on project open/close and recompilation. When an extension instance is replaced, `EditorExtension.Dispose()` is called so you can unsubscribe from events.

**Hot-loaded assemblies** live under **`Builds/EditorScripts/`** (or your project’s `BuildsPath` + `EditorScripts`). After **Scripts: Compile**, the editor rebuilds extensions from the **Game Engine assembly** (Standard Assets demos and reference add-ons such as **Batch tools**) **plus** every `EditorScripts_*.dll` in that folder (sorted by **filename**, case-insensitive), unless you add an optional manifest. Types with the same full name in a project DLL **override** the built-in copy.

**Optional `editor-extensions.json`** (same folder):

| Field | Purpose |
|-------|--------|
| `schemaVersion` | Must be `1`. Invalid JSON or wrong version yields a parse warning and the manifest is ignored. |
| `minEngineVersion` | If set, assemblies are **not** loaded when the running editor version (see `ProjectService.EngineVersion`) is lower. |
| `maxEngineVersion` | If set, assemblies are **not** loaded when the editor version is **greater** than this (inclusive cap). |
| `assemblies` | Ordered list of **filenames** to load (e.g. Roslyn output plus a prebuilt `MyPack.dll`). Missing files are skipped with a warning. When omitted or empty, all `EditorScripts_*.dll` files are loaded as above. |
| `displayName` | Optional label for **logs** and **Project → Validate Project** output. |
| `version` | Optional version string for logs and validation. |
| `author` | Optional author string for logs and validation. |
| `description` | Optional short description for validation output. |
| `homepageUrl` | Optional URL (documentation / source). |
| `dependsOnFiles` | Filenames that **must** exist in `EditorScripts/` before any DLL load; otherwise the whole hot load is skipped. |
| `trustedAssemblies` | Optional list of `{ "file": "Name.dll", "sha256": "HEX" }` entries. For each file that is part of the resolved load list, the on-disk SHA-256 must match or the whole hot load is skipped. |

After loading, the editor logs one **summary line** per refresh (extension count, optional manifest fields, hot DLL count, and loaded type names).

**Diagnostics:** The last load snapshot (DLL paths, manifest metadata, duplicate `EditorExtension` types, DLL load failures, `Contribute` errors, and command id collisions) is recorded for **Project → Validate Project**, which appends an **Extensions** section to the console. The built-in **Window → New Extensions Status Tab** (and command **Window: New Extensions Status Tab**) shows the same snapshot, optional `trustedAssemblies` details, and the last **Scripts: Compile** / **Compile** outcome from the script editor or command palette.

**Trusted hot-loaded DLLs:** See [EditorScripts trust and SHA-256](EditorScripts_Trust.md) for how to pin assemblies with `trustedAssemblies` in `editor-extensions.json` and compute hashes in CI.

**Editor shortcuts:** Create **`ProjectSettings/editor_shortcuts.json`** (see `Standard Assets/Code Examples/Add-on Template/editor_shortcuts.json.example`) mapping **command id** → gesture (`Ctrl+Alt+R`, `F5`, etc.). These run after built-in hardcoded shortcuts. The command palette shows the gesture when configured.

**Add-on dock panels:** From `Contribute`, call `ExtensionPanelRegistry.Register<TPanel>(title, DockRegion)` where `TPanel` is an Avalonia `Control` with a parameterless constructor. Tabs appear under **Window → Add-on panels** and as **`Window: {title} (add-on)`** in the command palette. For a custom factory (no parameterless constructor or extra setup), use `ExtensionPanelRegistry.Register(title, region, () => new MyPanel(...), typeof(MyPanel))`. Use `ExtensionPanelRegistry.GetPanelCommandId(typeof(MyPanel))` when wiring **`MenuBuilder.Command`** to the same panel command.

**Heavy work:** Use `EditorJobs.RunCpuThenUiAsync` to run CPU work off the UI thread and apply results on the UI thread (see `EditorJobs` in `EditorJobScheduler.cs`).

**Dependency DLLs:** References between assemblies in `EditorScripts/` are resolved from that same folder automatically.

See **`Standard Assets/Code Examples/Add-on Template/`** for a copy-paste manifest example and workflow notes.

### UIX Framework Integration
Extensions can use the **UIX framework** to create custom tool windows with a declarative widget API (21 built-in widget types, standalone windows, and custom chrome). See the [UIX Framework](11_UIX_Framework.md) document for full details on building rich UI with `VNode` trees, `UIXRenderer`, and `WindowKit`.

### Code Examples
The engine ships with example extensions in `Standard Assets/Code Examples/Custom Menu's/`:

| File | Description |
|------|-------------|
| `MinimalEditorExtensionSample.cs` | **Smallest** working add-on: two commands under **Tools → Minimal sample** |
| `BigMenuExtension - No Middleware.cs` | Menu with many items (demonstrates basic menu building without UIX) |
| `FullFeatureDemoExtension.cs` | Full demo of menus, sub-menus, separators, commands, and UIX widgets |
| `ListAndPropsDemo.cs` | List and property editing using UIX `VMount` for custom Avalonia controls |
| `Batch Tools/BatchToolsEditorExtension.cs` | Reference add-on: **Tools → Batch tools** — prefix/suffix rename, hierarchy count, log selection (menus + UIX + commands) |
| `Scene Tools/SceneReportEditorExtension.cs` | Reference add-on: **Tools → Scene report** — selection stats, behavior types, copy hierarchy paths (commands + clipboard + sample **Add-on panels** tab via `ExtensionPanelRegistry`) |
| `Project Tools/AssetLargestFilesEditorExtension.cs` | Reference add-on: **Tools → Project tools** — largest files under `Assets/` (CPU scan via `EditorJobs` + **Add-on panels** tab), preflight validation shortcut |

---

## Command Registry

Commands are named actions that can be invoked from menus, keyboard shortcuts, or code. They provide a centralized system for editor actions.

**Command id convention:** Use a stable, dotted namespace to avoid collisions with built-ins and other add-ons, e.g. `yourname.project.feature.action`. Duplicate ids overwrite the previous registration; diagnostics and **Validate Project** report collisions.

### Registering a Command

```csharp
CommandRegistry.Register(
    id: "myext.doSomething",
    displayName: "Do Something",
    exec: () => { Log.Info("Command executed!"); },
    canExec: () => SelectionService.Current != null);  // optional; default is always true
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `id` | `string` | Unique command identifier (use a prefix such as `myext.`) |
| `displayName` | `string` | Human-readable name (used by command lists) |
| `exec` | `Action` | The action to perform |
| `canExec` | `Func<bool>` | Optional; when provided, should return whether the command is enabled |

### Invoking a Command

```csharp
var cmd = CommandRegistry.TryGet("myext.doSomething");
if (cmd != null && cmd.CanExecute()) cmd.Execute();
```

Commands can be invoked from:
- Extension menus (via `MenuNodeKind.Item` with a Command action)
- Keyboard shortcuts
- Other scripts and commands

### Command Palette

**Window → Command Palette** (default **Ctrl+Shift+A**) lists **every** registered command, including those registered by add-ons. Each row’s subtitle includes the command **id**, so you can filter by id or display name. Duplicate command ids are discouraged: the last registration wins and a **warning** is written to the log.

---

## Inspector attributes and custom inspectors

### Default property list
The inspector lists public instance properties that are **readable and writable**, have no index parameters, and are not marked `[HideInInspector]`. GameObject **Enabled** and Behavior **Enabled** use header checkboxes; those properties are typically hidden with `[HideInInspector]` on the type.

### Inspector attributes (`Game_Engine.Core`)

```csharp
using Game_Engine.Core;

public class MyLight : Behavior
{
    [Persist, HideInInspector]
    public bool Enabled { get; set; } = true; // edited via component header

    [Persist, Range(0f, 10f)]
    public float Intensity { get; set; } = 1f;

    [Persist, AssetPath(AssetPathKind.Image, Label = "Cookie")]
    public string CookiePath { get; set; } = "";

    [Persist, AssetPath(".wav", ".ogg")]
    public string CustomSfxPath { get; set; } = "";
}
```

| Attribute | Purpose |
|-----------|---------|
| `[HideInInspector]` | Skip in the auto-generated property grid |
| `[Range(min, max)]` | Slider + numeric field (`float`, `int`, etc.) |
| `[AssetPath(AssetPathKind.Audio\|Image\|ModelOrImage)]` | Preset filters and drop zones |
| `[AssetPath(".ext", ...)]` | Custom extension list; optional `Label`, `DialogTitle`, `Watermark`, `DropHint`, `FilterName` |

Path strings are stored project-relative when possible. Import uses the shared `AssetPathEditor` in `Views/Inspector/`.

### Reference and path fields (no custom inspector required)
| Property type | Inspector UI | Drag-drop |
|---------------|--------------|-----------|
| `GameObject` | Scene object combo + **Clear** | Hierarchy row, or **`.prefab`** from Project (instantiates) |
| `Behavior` / `T : Behavior` | Combo of matching components on scene objects | GameObject from Hierarchy that has `T` |
| `string` + `[AssetPath]` or inferred `*Path` / `*File` / `*Asset` | `AssetPathEditor` (Import / Clear / hint strip) | Project file rows and OS file drops |
| `Mesh` (built-in primitive picker) | Primitive list + model drop | Model files from Project |

Project drags use `EditorDragFormats.ProjectNodePath`; Hierarchy drags use `GameObjectRef`. See [Editor Guide — Property editors](02_Editor_Guide.md#property-editors) and [Asset inspector mode](02_Editor_Guide.md#asset-inspector-mode).

### Built-in component inspectors
Engine components with non-trivial UI register through `ComponentInspectorRegistry` (see `Views/Inspector/BuiltinComponentInspectors.cs`). User scripts do not need this unless you ship editor-only chrome for your own types.

---

## Custom Inspectors

Override how a component appears in the Inspector panel for specialized editing experiences. Public contracts live in `Game_Engine.Views` (`InspectorContext`, `ICustomInspector`, `[CustomInspector]`) so compiled game scripts keep working.

### Method 1: ICustomInspector Interface

Implement `ICustomInspector` directly on your Behavior:

```csharp
using Avalonia.Controls;

public class MyComponent : Behavior, ICustomInspector
{
    [Persist] public float Value { get; set; } = 1f;

    public Control? BuildInspectorUI(InspectorContext ctx)
    {
        var panel = new StackPanel();
        panel.Children.Add(ctx.Header("Custom section"));
        panel.Children.Add(ctx.Row("Value", ctx.EditorForProperty(
            typeof(MyComponent).GetProperty(nameof(Value))!)));
        return panel;
    }
}
```

### Method 2: [CustomInspector] Attribute

Create a separate inspector class without modifying the target component:

```csharp
[CustomInspector(typeof(TargetComponent))]
public class TargetComponentInspector
{
    public Control? BuildInspectorUI(InspectorContext ctx)
    {
        var component = (TargetComponent)ctx.Target;
        // Build custom UI; reuse ctx.EditorForProperty / ctx.DefaultInspector as needed
        return null; // null → fall back to default property grid
    }
}
```

This is useful for providing custom inspectors for built-in components or third-party behaviors.

---

## Project Structure for Scripts

```
MyProject/
├── Assets/
│   ├── Scripts/
│   │   ├── PlayerHealth.cs          # Game logic scripts
│   │   ├── EnemyAI.cs
│   │   └── GameManager.cs
│   ├── Models/                       # 3D models
│   ├── Textures/                     # Image files
│   └── Materials/                    # Material definitions
├── Packages/
│   ├── MyExtension.cs               # Editor extensions
│   └── UtilityLib.cs                # Reusable utility scripts
├── Scenes/
│   └── MainScene.scene              # Scene files
├── Builds/
│   └── EditorScripts_20260214.dll   # Auto-generated compiled assembly
├── ProjectSettings/
│   └── input.bindings.json          # Input configuration
└── project.json                     # Project manifest
```

**Organization guidelines:**
- Place game logic scripts in `Assets/Scripts/`
- Place editor extensions and reusable tools in `Packages/`
- Both `Assets/` and `Packages/` are compiled together into a single DLL
- Use `Assets/` for game-specific code and `Packages/` for cross-project utilities
- Player builds skip editor extensions (Custom Menus, Scene/Project/Batch Tools) and Standard Assets UI scripts already linked into the player. If the same `.cs` filename exists in `Assets/Scripts` and Standard Assets, the Scripts copy is used.

---

## Hot-Reload Workflow

The engine supports a fast iteration workflow:

1. **Edit** a script in the built-in Script Editor (or any external editor)
2. **Compile** with **Ctrl+Shift+B** in the Script Editor (or just press Play — stale scripts compile automatically) — Roslyn compiles all scripts
3. **Instant update** — the new assembly is loaded immediately
4. **Test** in Play mode — new behavior logic takes effect without restarting
5. **Iterate** — make changes and recompile as often as needed

**Behind the scenes:**
- Each compile loads into a **collectible `AssemblyLoadContext`**
- The previous context is **retired**, not unloaded immediately — Game View may still hold old instances until remapped
- On compile (while editing) or on the next **Play** from Stop, `ScriptTypeReload` migrates or rematerializes `Behavior` instances onto the newest types
- After rematerialization, retired contexts are unloaded and extension menus are rebuilt

**Limitations:**
- Scene data persisted with old type definitions may need re-serialization if property names change
- Adding/removing `[Persist]` properties requires careful migration

---

## SceneManager — Runtime Scene Loading

The `SceneManager` static API allows scripts to load scenes at runtime (e.g., transitioning from a main menu to gameplay) or stream additive sub-scenes asynchronously. Scene activations and unloads are **deferred to the start of the next frame** so the scene tree is never mutated during iteration.

```csharp
// Load a scene by name (Single mode — replaces current scene)
SceneManager.LoadScene("Main Menu");

// Load a scene by file path
SceneManager.LoadSceneByPath("Levels/Level_01.scene");

// Load a scene additively (keeps existing scene objects intact)
SceneManager.LoadScene("HUD_Overlay", SceneLoadMode.Additive);

// Unload a previously loaded additive scene (destroys only its root objects)
SceneManager.UnloadScene("HUD_Overlay");

// Asynchronous scene loading (file I/O + JSON parsing on a background thread)
AsyncSceneLoadOperation op = SceneManager.LoadSceneAsync("Level_02", SceneLoadMode.Single);
op.AllowSceneActivation = false; // Hold activation at 0.9 progress until ready
op.Completed += (doneOp) =>
{
    if (doneOp.IsFaulted) LogError(doneOp.Error!);
    else LogInfo($"Activated {doneOp.SceneName}");
};
// Later (e.g. after fade-out):
op.AllowSceneActivation = true;
// Or await directly / via op.Task:
await SceneManager.LoadSceneAsync("Biome_Cave", SceneLoadMode.Additive);
await SceneManager.UnloadSceneAsync("Biome_Cave");

// Query loaded scenes
string? name = SceneManager.CurrentSceneName;
IReadOnlyList<string> additive = SceneManager.LoadedAdditiveScenes;
bool loaded = SceneManager.IsSceneLoaded("Biome_Cave");
bool pending = SceneManager.HasPendingLoad;

// Listen for scene load / unload events
SceneManager.SceneLoaded += (sceneName) => LogInfo($"Scene loaded: {sceneName}");
SceneManager.SceneUnloaded += (sceneName) => LogInfo($"Scene unloaded: {sceneName}");
```

**`AsyncSceneLoadOperation` progress stages:** `0.0` (started) → `0.5` (file read on background thread) → `0.9` (JSON parsed, waiting for `AllowSceneActivation`) → `1.0` (activated on main thread).

**Load sequence (`SceneLoadMode.Single`):**
1. Current scene is torn down (`OnDestroy` called on all behaviors) and additive scene tracking is cleared
2. Registries (audio, physics, UI) are cleared
3. New `.scene` file is instantiated on the main thread
4. Caches are rebuilt and `Awake()`/`Start()` are called on new behaviors
5. `SceneManager.SceneLoaded` event fires

**Additive load sequence (`SceneLoadMode.Additive`):**
1. New `.scene` root objects are appended to `SceneService.Root` and tracked under the scene's name
2. Caches are rebuilt and `Awake()`/`Start()` are called on the newly added behaviors
3. `SceneManager.SceneLoaded` event fires
4. Calling `UnloadScene(name)` / `UnloadSceneAsync(name)` destroys only that additive scene's root objects and fires `SceneManager.SceneUnloaded`

---

## SceneQuery — Finding Objects at Runtime

The `SceneQuery` static class provides utilities for searching the scene hierarchy from scripts:

```csharp
// Find all enabled behaviors of a specific type
var allCameras = SceneQuery.FindBehaviors<Camera>();
var enemies = SceneQuery.FindBehaviors<EnemyAI>().ToList();

// Find a GameObject by name (first match, depth-first search)
var player = SceneQuery.FindByName("Player");

// Find a GameObject by hierarchical path
var weapon = SceneQuery.FindByPath("Player/RightHand/Weapon");
```

| Method | Description |
|--------|-------------|
| `FindBehaviors<T>()` | Returns all enabled behaviors of type `T` across the entire scene |
| `FindByName(name)` | Returns the first GameObject matching the name (or null) |
| `FindByPath(path)` | Finds a GameObject by `/`-separated path (e.g., `"Parent/Child/GrandChild"`) |

---

## Scripting API — components, objects, transforms, math

Unity-style helpers available on `Behavior` and `GameObject` (namespace `Game_Engine.Core`; math types are `System.Numerics`).

**Components:**

| Call | Notes |
|---|---|
| `GetComponent<T>()`, `TryGetComponent<T>(out c)`, `GetComponents<T>()` / `GetComponents<T>(list)` | `T` may be an interface |
| `GetComponentInChildren<T>(includeInactive = false)`, `GetComponentsInChildren<T>(…)` / `(list, …)` | Includes the object itself |
| `GetComponentInParent<T>()` | The object itself, then its ancestors |
| `AddComponent<T>()`, `gameObject.AddComponent(Type)` | Runs `Awake`/`OnEnable` now and `Start` before the next update during play |
| `CompareTag("Enemy")` | |

**Objects:**

| Call | Notes |
|---|---|
| `GameObject.Find("Player")` / `Find("Ship/Turret")` | Active objects only; a path with `/` walks the hierarchy (a leading `/` anchors at a root) |
| `GameObject.FindWithTag(tag)`, `FindGameObjectsWithTag(tag)` | |
| `FindObjectOfType<T>(includeInactive)`, `FindObjectsOfType<T>(…)` | Components or interfaces |
| `Instantiate(original, parent?)`, `Instantiate(original, position, rotation, parent?)` | Deep clone; `position`/`rotation` are world space |
| `Instantiate(prefab, position, rotation, parent?)`, `prefab.Instantiate(…)`, `Prefab.Instantiate("Prefabs/Bullet.prefab", pos, rot)` | Prefab JSON is parsed once and cached (reloaded when the file changes) |
| `Destroy(go)`, `Destroy(go, seconds)`, `Destroy(component)` | |
| `DontDestroyOnLoad(go)` | Moves a root object (or the root of `go`) into the persistent set that survives `SceneManager.LoadScene` in Single mode; `SceneManager.DontDestroyOnLoadObjects` lists them. Cleared when Play stops |

**Transform world API** (`Transform`):
- **Local and world pose:** `LocalPosition`, `LocalRotation` (quaternion) and `LocalScale`; `WorldPosition`, `WorldRotation` and `LossyScale`. The world setters account for the parent.
- **Matrices and directions:** `LocalToWorldMatrix` / `WorldToLocalMatrix`, cached until the transform or a parent changes. `Forward` (−Z), `Back`, `Right` and `Up`.
- **Conversions:** `TransformPoint` / `InverseTransformPoint`, `TransformDirection` / `InverseTransformDirection`, `TransformVector` / `InverseTransformVector`.
- **Movement:** `LookAt(target[, up])`, `Translate(delta, worldSpace)`, `Rotate(euler, worldSpace)`, `RotateAround(point, axis, deg)`, `SetPositionAndRotation(worldPos, worldRot)`.
- **Parenting:** `gameObject.SetParent(parent, worldPositionStays)`.

`Position`/`Rotation`/`Scale` (local `Vector3`, Euler degrees) are unchanged.

**Math:** `Mathf` (float `Clamp`/`Clamp01`, `Lerp`/`LerpUnclamped`/`InverseLerp`, `LerpAngle`/`DeltaAngle`, `MoveTowards`/`MoveTowardsAngle`, `SmoothStep`, `SmoothDamp`, `Repeat`, `PingPong`, `Approximately`, `NextPowerOfTwo`, `PerlinNoise`, `Deg2Rad`/`Rad2Deg`/`PI`/`Epsilon`, and vector `MoveTowards`/`ClampMagnitude`/`Angle`). Random values come from **`Rand`**, named so to avoid clashing with `System.Random`: `Rand.InitState(seed)`, `value`, `Range(min, max)` (the int overload excludes `max`), `Chance(p)`, `onUnitSphere`, `insideUnitSphere`, `insideUnitCircle`, `rotation`, `Pick(list)`.

**Resources:** `Resources.Load<T>(path)` / `await Resources.LoadAsync<T>(path)` resolve `path` (extension optional) against the project root, `Assets/Resources/`, `Resources/` and `Assets/`. Supported types are `Prefab`, `Texture2D`, `MaterialAsset`, any `DataAsset` subclass, `AnimationClip`, `string` (text) and `byte[]`. `LoadAsync` reads on a worker thread, so instantiate the result on the main thread.

**Object pooling:**

```csharp
using System.Numerics;
using Game_Engine.Core;

public class Gun : Behavior
{
    GameObjectPool? _bullets;
    public override void Start() => _bullets = new GameObjectPool(Prefab.Load("Prefabs/Bullet.prefab")!, prewarm: 32);
    public void Fire() => _bullets!.Spawn(Transform.WorldPosition, Transform.WorldRotation);
    public void Return(GameObject bullet) => _bullets!.Release(bullet); // deactivates, ready for reuse
}
```

`GameObjectPool(prefab | template, prewarm, maxSize)`: `Spawn(pos, rot, parent?)` reactivates (or creates) an instance; `Release(go)` deactivates it, and destroys objects the pool doesn't own; `Clear()` destroys the inactive ones. Behaviors implementing `IPoolable` get `OnSpawnFromPool()` / `OnReturnToPool()`. For plain objects use `ObjectPool<T>(create, onGet, onRelease, onDestroy, maxSize)` with `Get`/`Release`/`Prewarm`/`Clear`.

**Async scene instantiation:** `SceneManager.LoadSceneAsync` reads and parses on a background thread but builds every object in one main-thread frame at activation. Time-sliced (multi-frame) instantiation is not implemented yet. For very large scenes, split content into additive scenes, or spread spawns over frames with a coroutine.

---

## Runtime UI API

Scripts can interact with the runtime UI system (Canvas, UIText, UIButton, etc.) to build and control in-game interfaces:

```csharp
// Get a UI button and subscribe to clicks
var btn = GetComponent<UIButton>();
btn.OnClick += () => LogInfo("Clicked!");

// Update a health bar fill
var healthImg = SceneQuery.FindByPath("HUD/HealthBar/Fill")
    ?.Behaviors.OfType<UIImage>().FirstOrDefault();
if (healthImg != null)
    healthImg.FillAmount = currentHealth / maxHealth;

// Update score text
var scoreText = SceneQuery.FindByPath("HUD/ScoreText")
    ?.Behaviors.OfType<UIText>().FirstOrDefault();
if (scoreText != null)
    scoreText.Text = $"Score: {score}";

// Check if pointer is over UI (to avoid game input)
if (!UIEventSystem.PointerOverUI)
{
    // Process game input (shooting, camera, etc.)
}

// Keyboard / gamepad focus (arrows move spatially; NavigateUp/Down/Left/Right override)
UIEventSystem.Focus(GetComponent<UIButton>());

// Scroll a list to the end
var list = SceneQuery.FindByName("ItemList")?.GetComponent<UIScrollView>();
list?.SetNormalizedPosition(1f);

// Standard Assets hotbar prefab (HotbarController on the canvas root)
var hotbar = SceneQuery.FindBehaviors<HotbarController>().FirstOrDefault();
hotbar?.SetSlotIcon(0, "Assets/Icons/sword.png");
```


---

## Runtime Planet Manipulation API

Planet voxel edits are available at runtime through `PlanetTerrain` and `PlanetManipulator`.
Brush centers you pass are **world** positions; the engine converts them with `WorldToLocal` (`PlanetSpace`: subtract planet center, then unscale). Live strokes persist in a `.planetvox` sidecar next to the `.planet` (`SaveVoxelEdits` / `SavePlanetAsset`). Network RPCs stay world-space on the wire.

Do not hardcode `new Vector3(0, Radius + 5, 0)` (that is only the +Y pole). Cast from the camera or tool look ray:

```csharp
using System;
using System.Linq;
using Game_Engine.Core.Component;
using Game_Engine.Core.Input;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

public sealed class PlanetLookDig : Behavior
{
    PlanetTerrain? _planet;

    public override void Start()
    {
        _planet = PlanetTerrain.ActivePlanets.FirstOrDefault();
    }

    public override void Update()
    {
        if (_planet == null || gameObject == null) return;

        var tr = gameObject.Transform;
        var origin = new SN.Vector3((float)tr.Position.X, (float)tr.Position.Y, (float)tr.Position.Z);

        // Same look convention as Camera.GetViewMatrix (local -Z). Works on the equator / -Y, not only +Y.
        float Deg2Rad(double d) => (float)(Math.PI / 180.0 * d);
        var rot = SN.Matrix4x4.CreateFromYawPitchRoll(
            Deg2Rad(tr.Rotation.Y), Deg2Rad(tr.Rotation.X), Deg2Rad(tr.Rotation.Z));
        var forward = SN.Vector3.TransformNormal(new SN.Vector3(0f, 0f, -1f), rot);
        if (forward.LengthSquared() < 1e-10f) return;
        forward = SN.Vector3.Normalize(forward);

        if (!_planet.Raycast(origin, forward, maxDistance: 400f, out PlanetDensityHit hit))
            return;

        var local = _planet.WorldToLocal(hit.Point); // planet-local unscaled (same as .planetvox)

        if (Input.GetMouse(MouseButton.Left))
            _planet.DigSphere(hit.Point, radius: 8f, strength: 12f, falloff: 0.55f);
        if (Input.GetMouse(MouseButton.Right))
            _planet.BuildSphere(hit.Point, radius: 8f, strength: 10f, falloff: 0.55f);

        if (Input.GetKeyDown(KeyCode.R))
            PlanetManipulationApi.DigSphere(hit.Point, radius: 14f, strength: 8f, planet: _planet);
    }
}
```

`Raycast` is an alias of `RaycastDensity`. `Spherecast` is the thick query used by `Rigidbody` / `CharacterController`. `SampleSurfaceRadius` is outer crust only (water, orbit, vegetation estimates — not cave-floor contact).

Edits mark affected leaves dirty for a full remesh (stacked interior shells regenerate together). Interior cave walls use the same density field the ray hits.

`PlanetManipulator` is a reusable brush with persisted `Mode`, `Radius`, `Strength`, `Falloff`, `MaxRatePerSecond`, and `ApplyAt` / `DigAt` / `BuildAt`. If `AutoApply` is on, it rays from the manipulator GameObject toward the planet center (then away if needed) and paints the **surface hit**, not the planet pivot. Gameplay tools can still call `ApplyAt` with an explicit world point.
