# Engine.Player.XboxUwp

This is the **Xbox Dev Mode** player: a UWP app that draws through **ANGLE** (OpenGL ES 3 → Direct3D 11) on a `SwapChainPanel`. It runs the same `Core/` planet and scene code as the desktop Avalonia player, with a few console-specific paths gated on `XBOX_UWP`.

## Getting builds onto the console

1. In the editor: **Build Settings → Xbox**. Set **Package type** to **App** or **Game** (default App), then **Build** (or Build & Run). That stages `Builds/Xbox/VisualStudio/` with your `Data/`, scenes, and this project.
2. Open the generated `.sln` in Visual Studio 2022, pick **x64**, set the launch profile to **Remote Machine** (your Dev Home IP), sign in a user on the Xbox, then **Deploy** or F5.
3. For a **Game** package, confirm **App type → Game** if Dev Home still lists App after a clean install (see below). Then launch once and grab `LocalState\player.log` if you need a settled run log.

On first boot the title prints `GL_VERSION` and `GL_RENDERER`. You need **OpenGL ES 3** on a real **Direct3D11** device—not WARP, not ES 2. If that check fails, 3D stops there on purpose.

Retail Xbox still needs ID@Xbox and GDKX. This tree is a **Dev Mode UWP** title, not a GDK package.

### App vs Game packages

Build Settings → **Xbox** → **Package type** chooses the UWP package:

- **App** (default) writes the previous App manifest (`internetClient`, `userAccountInformation`).
- **Game** writes the same UWP identity and `Application Id="App"` entry point. The game resource budget (~5 GB, full GPU) comes from Dev Home **App type → Game**. Planet titles should build as **Game** and set that App type.

`Application Id="App"` is only the UWP application id string. Category / SCID / `MicrosoftGame.config` apply to Store / **GDK**, not this Dev Mode UWP host. Do not add `expandedResources`: it is deprecated and Store certification rejects it on Xbox.

**If Dev Home still shows App after a Game deploy:**

1. Open **Dev Home** on the console.
2. Under **My games & apps**, highlight this package (do not launch yet).
3. Press **View** (two overlapping squares on the pad).
4. Choose **View details**.
5. On **App type**, change **App → Game** (A, D-pad down, A).
6. Press **B** to leave details. Prefer **Restart console** from Dev Home before measuring perf.

**Keep future deploys as Game (recommended):**

1. Open **Xbox Device Portal** (Dev Home → Remote Access URL).
2. **Settings → Preference Settings** → enable **Treat UWP apps as games by default** (`DefaultUWPContentTypeToGame`).
3. Reboot the console, then redeploy.

**Redeploy warning:** An incremental Deploy/F5 that keeps the same package identity often leaves **Game** alone. A **remove + reinstall**, **publisher/identity change**, or Visual Studio **always reinstall app** can register the package as **App** again unless the Device Portal default above is on. After any clean install, re-open **View details** and confirm **Game** before blaming rendering.

### Redeploy + short settled `player.log`

1. Deploy from VS (**Remote Machine**, **x64**, prefer **Release** for timing).
2. For Game packages, confirm **App type = Game**, then launch from Dev Home / F5.
3. Wait until gameplay is up and `FrameProfile` lines start (first boot after shader/ANGLE changes can stall tens of seconds while `LocalCache\Shaders` fills).
4. Download the log:
   - **Xbox:** Device Portal → File explorer → `LocalAppData` → `Packages` → `<package family name>` → `LocalState` → `player.log`
   - **PC sideload:** `%LOCALAPPDATA%\Packages\<package family>\LocalState\player.log`
5. A short settled clip is enough: host render-path line, shadow budget, a few `FrameProfile` rows, then any errors.

## Native DLLs (`native/x64`)

Ship these next to the player executable:

| File | Role |
|------|------|
| `libEGL.dll`, `libGLESv2.dll` | **Release** ANGLE from vcpkg (`angle:x64-uwp-rel` with overlay triplet `VCPKG_BUILD_TYPE release`; same chromium_7258 / `d9fc4a372074` line as before) |
| `z.dll` | Release zlib companion for that ANGLE build |
| `MSVCP140_APP.dll`, `VCRUNTIME140_APP.dll`, `VCRUNTIME140_1_APP.dll` | Release UWP CRT imports (from **Microsoft.VCLibs.140.00** x64 in the Windows SDK store layout) |
| `assimp.dll` | Windows Store build of Assimp 4.1.0 |
| `d3dcompiler_47.dll` | HLSL compile at link time |

Do **not** ship debug ANGLE or `*D_APP.dll`, `ucrtbased.dll`, or `zd.dll` with a release player—the old debug GLES stack was tens of megabytes and made uniform uploads orders of magnitude slower under a debugger.

To rebuild ANGLE locally:

```text
vcpkg install angle:x64-uwp-rel
```

Copy the `bin` outputs into `Engine.Player.XboxUwp/native/x64` and into the staged `Builds/Xbox/VisualStudio/native/x64` if you test from a project build folder.

## What lands in the package

`Core/Editor/XboxContentStager.cs` fills `Data/` from:

- Assets referenced by the chosen build scenes (materials, prefabs, JSON, models, textures).
- Paths your game scripts mention as literals (folder names in strings get packed; paths built only at runtime from variables do not).
- For each imported model: sibling `_Materials`, `_Animations`, and textures the FBX names.

Paths that only exist on another PC are copied under `Data/Assets/_external` and the staged scene is rewritten to match. Missing files show up as build warnings.

The installed package is **read-only**. The player does not write materials, bone clips, terrain saves, or a project manifest back into `Data/`.

## Logs and “why is it slow?”

Everything the engine prints also goes to **`LocalState\player.log`**.

- **PC sideload:** `%LOCALAPPDATA%\Packages\<package family>\LocalState\player.log`
- **Xbox:** Device Portal → your app → `LocalState`

Recent host work added **`FrameProfile`** lines in that log: rolling FPS, time per frame slice (planet ground, plants, shadows, UI, …), GPU upload counts, chunk bake state, and app memory. Read the slowest-frame breakdown before chasing random GL crashes.

The loop also notes **Debug vs Release**, whether a **debugger is attached**, and **Device Family** (Desktop vs Xbox). Debug + F5 on a large planet is not comparable to a deployed Release build—especially while the height map is still baking.

**First launch after a shader or ANGLE change** compiles and caches linked programs under `LocalCache\Shaders` (`.glbin`). That pass can take tens of seconds; later launches reuse the cache. Cache keys include a stamp of `libGLESv2.dll` so swapping debug/release ANGLE does not reuse incompatible binaries.

## How the console build differs from desktop

These are the main switches—desktop editor Game View is unchanged unless noted.

**Rendering**

- **Deferred (default when shaders + G-buffer succeed):** when `ProjectSettings/rendering.json` has `useDeferredRendering: true` (default), the host links GBuffer + DeferredLight on startup (`throwOnInitialError: false`). If both succeed, `GameRenderPipeline.PreferForward` clears and the shared desktop deferred stack runs (SSAO/GTAO, SSR, TAA, VolFog, bloom, DoF, motion blur, sun shafts when quality and the volume allow). Set environment variable **`GAMEENGINE_XBOX_DEFERRED=0`** before launch to skip deferred compile and stay forward; **`=1`** forces the compile attempt. `LocalState\player.log` logs `[XboxProbe]` GPU limits, `[Host] Render path:`, chosen G-buffer RT formats (RGBA16F vs RGBA8), and per-shader link timing. Incomplete G-Buffer FBO falls back to RGBA8 attachments, then to **this frame's** forward path if still incomplete—deferred stays the default once a complete FBO has succeeded.
- **Forward fallback:** if deferred link fails, play uses the forward path: HDR `SceneFbo`, bloom, fog, grading, vignette, FXAA, DoF, and VolFog in `PlayerFrameRenderer`. First launch shader link can still stall inside ANGLE `glLinkProgram` for heavy programs; binary cache under `LocalCache\Shaders` helps later boots.
- **Render scale:** internal 3D is off-screen. Series S targets **1080p internal** when the panel is larger, then FSR1 upscales to panel size. `PlayerFrameState.RenderScale` stays **1** so the menu is not letterboxed. Dynamic resolution uses CPU frame time because Xbox GPU timers are unavailable.
- **Shadows (budget):** **2-cascade CSM** at **384×384** per cascade (`MaxShadowDistance` = **120** world units) plus fallback single `ShadowMapGPU` at 384. Far cascade skips planet-leaf redraw (`SkipPlanetLeafShadows` for cascade index > 0) so the Shadows `FrameProfile` slice does not pay full crust cost twice. Host logs `[Host] Shadow budget: …` and `[Shadows] Xbox CSM budget: …`. Clamp still allows ≤512 if you raise `csmResolution`. Local point/spot shadows use a **≤1024** atlas (one shadowed spot, no cube shadows). If atlas allocate fails, local lights stay unshadowed. Desktop stays **4-cascade** (typically 1024 / 160 wu).
- Planet crust prefers **Linear + `GBUFFER_PASS`** while deferred is active (Xbox Auto crust writes the G-buffer even in Gamma so SSAO/SSR/TAA see terrain). Vegetation, water, and atmosphere stay forward. Dig atlas stays off. The crust still uses the **`TARGET_XBOX`** branch in `PlanetTerrain.frag.glsl` (unrolled ANGLE-friendly triplanar/splat path).
- **Planet clouds:** raymarch capped at **12** steps (up to **10** from ground view on Xbox); desktop allows more steps via `CloudStepCount`.
- **GLES skinning** uses `uBones[48]` (128 matrices exceed `MAX_VERTEX_UNIFORM_VECTORS`); bone indices are clamped in the ES shader path.
- **No `glBindVertexArray(0)`** on Xbox after mesh/grass/fullscreen setup—ANGLE treats it as illegal and the next draw can AV.
- **GPUMesh** re-binds VAO/VBO/EBO and vertex layout each draw so grass instancing does not leave skinning attribs enabled on static meshes.
- **Shader binary cache** directory is set in `XboxGameLoop` before the first frame renders.

**Planet**

- Height **bake resolution** 256 on console (512 on desktop), aligned between terrain and density sampling.
- Biome **CPU textures** decode on a **background thread** one file at a time; the render thread only binds finished results (stops multi-second “planet ground” frames during load).
- Cubemap splat upload: **RGBA8 atlas**, one face per frame on Xbox.
- **PlanetScatterRenderer**: runtime caps GPU scatter at **512** on UWP (`MaxInstances` in the scene can be higher; see `PlanetScatterRenderer`).
- **Grass**: instanced draws split into batches of 64 instances on Xbox.
- Vegetation waits for biome streaming to finish before tree model imports; grass carpet still runs. `ConsoleTight` budgets are tighter than desktop but were raised modestly after a tree-spawn loop fix (invalid placements no longer spin forever).

**Fauna**

- Rigs import **one species at a time** on a worker; the game thread does not queue the whole table at once.
- On UWP, finished rigs can become prototypes without a heavy JSON round-trip; spawn rate and herd size are capped so Assimp does not pile up with terrain work.
- **Duplicate planet behaviors** (second Scatter/Life Streaming from graph apply) are stripped on load—keep **one** of each on “Earth test” in the scene file.

**Materials**

- Animal color maps are **not** auto-cutout from loose alpha (that made bodies invisible). Leaf detection requires a real mask (clear background + solid subject).

**Host loop**

- `GpuMeshReleaseQueue.Drain` runs before each frame’s draw pass so replaced chunk meshes are freed without evicting the whole mesh cache mid-walk.
- The game loop **catches per-frame exceptions** (logs full stack to `player.log` and, when a debugger is attached, to Visual Studio Output); only aborts after **10 consecutive** frame failures. Fatal loop errors unhide host chrome and show status text instead of freezing on the last frame.

## Xbox vs Editor — PostProcess visual checklist (SSAO / SSR / TAA)

Deferred on Xbox runs SSAO / SSR / TAA when the volume and quality tier enable them **and** `player.log` shows a deferred path (`[Host] Render path: deferred (GBuffer + DeferredLight)`). Forward fallback still runs bloom / fog / grading / FXAA / DoF / VolFog. Quality **allows** effects; a `PostProcessVolume` (or spawn defaults) **enables** them.

| Check | Editor / desktop | Xbox UWP |
|-------|------------------|----------|
| Render path | Game View deferred | `player.log`: `[Host] Render path: deferred …` and `[XboxProbe]` lines (else force/fix with `GAMEENGINE_XBOX_DEFERRED`) |
| Enable effects | Inspector on `PostProcessVolume`: `SSAOEnabled`, `SSREnabled`, `TAAEnabled` | Same component fields. `PlanetPlayerSpawner.AttachPostProcess` enables **light SSAO** (`SSAOSamples` 12) and **TAA** on Xbox; SSR stays off until you flip it |
| Confirm shaders | Deferred post stack linked | `player.log` shader lines: `ssao` / `ssr` / `taa` after gbuffer + deferred-light (skipped if core link failed). Hi-Z SSR runs only when RGBA16F targets complete; otherwise legacy SSR. Missing velocity RT → TAA depth fallback |
| Sample budget | SSAO samples up to 32 | Runtime clamp **≤16** in `GameRenderPipeline`; GTAO uses the low-end slice/step table |
| Visual expect | Full deferred AO / reflections / temporal AA on opaque G-Buffer | Planet crust writes the G-buffer while deferred is active, so contact AO / SSR / TAA can land on terrain. Vegetation, water, and atmosphere stay forward overlays |
| Perf | Profiler panel | `FrameProfile` Shadows / Post slices in `player.log`. Internal 3D is 1080p when the panel is larger |

**Quick enable without code:** set `SSAOEnabled` / `SSREnabled` / `TAAEnabled` on the player camera’s `PostProcessVolume` in the scene (or toggle after spawn). Prefer SSAO first; SSR ray steps and TAA history cost more on Dev Mode App GPU. Game packages should still set Dev Home **App type → Game**.

## Audio, input, textures

- **Audio:** WAV/MP3 through **AudioGraph**; Ogg is skipped on console.
- **Input:** `Windows.Gaming.Input` gamepads.
- **Textures:** build may emit BC1/BC3 `.dds` sidecars beside material paths; the console loads those instead of compressing at runtime. Engine-side TGA/TIFF decode applies where the desktop does.

## When something is missing or the planet scene fails to load

1. Read `player.log` for the scene load line and any JSON parse errors.
2. Confirm the staged `Data/Scenes/planet.scene` is valid JSON (a duplicated scatter block in the past broke loads with “`}` is invalid without a matching open”).
3. Confirm **Game** app type and **Release** natives if you are chasing freezes that only happen under Debug + debugger.

For editor-side packaging steps and GDK vs UWP, see [12_Build_Settings.md](../Game-Engine/Docs/12_Build_Settings.md).