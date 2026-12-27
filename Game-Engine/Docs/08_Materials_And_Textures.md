# Game Engine — Materials and Textures

## Material System

Materials define how surfaces appear when rendered. They support a physically-based rendering (PBR) workflow with metallic/roughness properties, multiple texture slots, transparency, and alpha cutoff.

---

## Material Properties

| Property       | Type    | Default           | Description                               |
|----------------|---------|--------------------|-------------------------------------------|
| `BaseColor`    | `Color` | `White (1,1,1,1)` | Base albedo color (RGBA)                  |
| `Metallic`     | `float` | `0.0`             | 0 = dielectric (plastic, wood), 1 = full metal (gold, silver) |
| `Roughness`    | `float` | `0.5`             | 0 = mirror smooth, 1 = fully rough/matte |
| `Transparent`  | `bool`  | `false`           | Enable alpha blending                     |
| `AlphaCutoff`  | `float` | `0.5`             | Pixels below this alpha are discarded     |

### PBR Lighting Model
Forward (`Standard.frag.glsl`), deferred (`DeferredLighting.frag.glsl`), flat terrain, and planet crust share **Cook-Torrance GGX** metallic/roughness lighting from `Common/PBR.glsl`:

| Component | Description |
|-----------|-------------|
| **Direct** | `EvaluateCookTorrance` — Lambert diffuse (`albedo/π`) + GGX NDF, Smith-Schlick geometry, Fresnel-Schlick; `F0 = mix(0.04, albedo, metallic)` |
| **Specular IBL** | Split-sum: prefiltered env (ReflectionProbe mip or procedural sky) × analytic **EnvBRDF** (Karis/UE4) |
| **Diffuse IBL** | Hemisphere irradiance approx × `(1 − F)(1 − metallic)` |
| **Local lights** | Point (and deferred tiled spot) with distance attenuation through the same BRDF |
| **Shadows** | Cascaded shadow maps multiply the primary directional contribution |

Vegetation cards keep a wrapped-diffuse path with optional wet Cook-Torrance sheen. Planet weather modulates crust **roughness** (wet/puddles polish; snow mid-rough) rather than adding separate Blinn highlights.

---

## Texture Slots

Each material can have multiple texture slots with different usage types:

| Usage       | Texture Unit | Description                                    |
|-------------|-------------|------------------------------------------------|
| `Albedo`    | 0           | Base color texture (multiplied with BaseColor) |
| `Normal`    | 1           | Normal map for per-pixel surface detail        |
| `Specular`  | 2           | Specular intensity/color map                   |
| `Metallic`  | 3           | Per-pixel metallic map (grayscale)             |
| `Roughness` | 4           | Per-pixel roughness map (grayscale)            |
| `Occlusion` | 5           | Ambient occlusion map (darkens crevices)       |
| `Emission`  | 6           | Self-illumination map (glows without light)    |
| `Opacity`   | —           | Alpha/transparency map                         |
| `Height`    | —           | Height map for parallax. On a 16-unit context the terrain shader keeps splat normals 0–4 and reads parallax from the normal-map alpha. Normals 5–7 and dedicated height maps are compiled in only when the device reports more texture units. |

### Texture Slot Structure
Each slot contains:
- **Texture** — the loaded `Texture2D` image data (RGBA bytes)
- **Usage** — the slot type from the table above
- **SourcePath** — project-relative path to the image file on disk

Both `RuntimeTexSlot` and `MaterialTexture` formats are supported for texture binding.

### Texture Loading Pipeline
Runtime loading goes through `Texture2D.FromFile` (cached by absolute path):

1. Image file is read from disk (PNG, JPG, BMP, WebP, TGA, TIFF, DDS, **PSD**, **PSB**, …)
2. **SkiaSharp** decodes most formats to an RGBA byte array; **TGA/TIFF** and **PSD/PSB** fall back to **Magick.NET** when Skia cannot decode them
3. The `Texture2D` object is created with width, height, and pixel data
4. On first render, `ResourceCache.GetTexture()` uploads to the GPU using the image's [import settings](#texture-import-settings). Without a sidecar the defaults are:
   - Format: `GL_RGBA8` (8 bits per channel)
   - Mipmaps are auto-generated (`GL_GenerateMipmap`)
   - Filtering: **Trilinear** (linear mipmap for minification, linear for magnification), 16× anisotropy
   - Wrapping: **Repeat** on both S and T axes
   - Images loaded by `SpriteRenderer` / `Tilemap` instead default to **Point**, **Clamp**, no mipmaps
5. The `GPUTexture` handle is cached — subsequent renders reuse the cached GPU resource. Changing import settings bumps a revision so every Scene/Game view re-uploads that texture on its next bind

### Texture Import Settings
Each image can have an import-settings sidecar, `<image>.import.json` (e.g. `hero.png.import.json`), next to it.
Select an image in the **Project** panel; the Inspector shows **Import Settings**:

| Setting | Values | Default |
|---|---|---|
| Texture Type | Default, Sprite, NormalMap, UI (choosing one applies its defaults) | Default |
| Filter | Point, Bilinear, Trilinear | Trilinear |
| Wrap | Repeat, Clamp, Mirror | Repeat |
| Generate mipmaps | on/off | on |
| Anisotropy | 1–16 (ignored for Point) | 16 |
| sRGB | on/off (never for NormalMap) | off |

- **Pixel Art preset**: Point + Clamp + no mipmaps, so pixel art stays sharp with no edge bleeding.
- **Apply** writes the sidecar; every Scene/Game view re-uploads the texture on its next frame. **Revert** discards unsaved edits; **Reset to defaults** deletes the sidecar.
- **No sidecar** = engine defaults, so existing projects look the same — except sprite/tilemap images, which use the **Sprite** defaults until you save a sidecar. If one image is used both as a sprite and on a 3D material, save a sidecar to pick one behavior.
- Settings apply to every texture uploaded through `ResourceCache.GetTexture`: materials (including BCn `.dds`-compressed textures), sprites, tilemaps, UI images and the sky. Terrain texture arrays and PlanetGpuGrass uploads ignore them.
- sRGB uploads `SRGB8_ALPHA8` (or the sRGB BCn variant), so sampling returns linear color. In **Linear** color space, albedo, emissive, particle, and sky color textures decode as sRGB even when this sidecar flag is off. In **Gamma**, leave sRGB off unless a custom shader expects linear input. Normal maps never use sRGB.
- Renaming or moving an image in the Project panel moves its sidecar with it. Player builds copy `*.import.json` next to each packaged image, and the player reads them at runtime.
- Code: `TextureImportSettings.Load/Save/Resolve`, `TextureImportSettings.ToGl(settings)` (pure GL mapping), `ResourceCache.InvalidateTexture(path)`.

### Fallback Texture
When a texture is missing or fails to load, a **1x1 white fallback texture** is used (`ResourceCache.GetWhiteTexture()`). This ensures rendering continues without visual artifacts.

---

## Material Files (.material)

Materials can be saved as standalone asset files in JSON format:

**Simple JSON** (legacy / quick hand-editing):

```json
{
  "BaseColor": "#FFFFFFFF",
  "Metallic": 0.0,
  "Roughness": 0.5,
  "Transparent": false,
  "AlphaCutoff": 0.5,
  "Textures": [
    {
      "Usage": "Albedo",
      "Path": "Assets/Textures/brick_albedo.png"
    }
  ]
}
```

**Asset pipeline JSON** (created by the editor; supports custom shaders):

```json
{
  "name": "Brick",
  "type": "Material",
  "version": 1,
  "shader": "Assets/Shaders/Brick.shader",
  "parameters": {
    "Tint": "#FFFFFFFF",
    "Metallic": 0.0,
    "Roughness": 0.5,
    "Transparent": false,
    "AlphaCutoff": 0.5
  },
  "textures": {
    "Albedo": "Assets/Textures/brick_albedo.png",
    "Normal": "Assets/Textures/brick_normal.png"
  },
  "properties": {
    "floats": { "_DetailStrength": 0.5 },
    "colors": { "_RimColor": "#FF4488FF" },
    "texturePaths": { "_DetailTex": "Assets/Textures/detail.png" }
  }
}
```

The optional **`properties`** object is a serialized **`MaterialPropertyBag`** — per-uniform overrides keyed by GLSL name (e.g. `_Metallic`, `_MainTex`) for custom `.shader` and Surface shaders. Standard PBR fields still live under **`parameters`** and **`textures`**.

### Referencing Materials
`MeshRenderer` components reference materials by path:
```csharp
MaterialPaths = ["Assets/Materials/Brick.material"]
```

**Multi-material support:** `MeshRenderer.MaterialPaths` is a `List<string>`, allowing multiple material references for multi-part objects.

### Material Resolution
Materials are resolved at scene load time through the `MaterialRebind` system:
1. `MeshRenderer.OnEnable()` calls `ResolveMaterials()`
2. Each path in `MaterialPaths` is loaded via `ProjectService`
3. The loaded `Material` objects are cached in `ResolvedMaterials`
4. Both the full asset pipeline format and a simpler JSON format are supported

---

## Creating Materials

### In the Project Panel
1. Project Panel **+** flyout → **New Material**
2. Name the `.material` file
3. The file is created with default PBR properties

### In the Inspector
When a `MeshRenderer` is selected, the Inspector shows:
- **Color picker** — base tint color (multiplied with material BaseColor)
- **PBR sliders** — Metallic and Roughness values
- **Texture slots** — "..." browse buttons for each texture usage type
- **Material path** — displays the referenced `.material` file
- **Custom shader** — when the material references a `.shader`, the Inspector builds **dynamic property rows** from `ShaderFileParser` / `ParsedShaderFile.Properties` (`Color`, `Float`, `Int`, `Texture2D`, toggles) bound through `MaterialPropertyBag`
- **Wireframe toggle** — render as wireframe lines only
- **Line width** — wireframe line thickness (default: 1.0)
- **Shadow toggles** — Cast Shadows and Receive Shadows checkboxes
- **Double-sided toggle** — disable backface culling
- **Invert front face** — swap front/back face winding order

### Assigning Materials
1. Select a MeshRenderer in the Inspector
2. Click the material path field or "..." button
3. Browse to a `.material` file
4. The material is loaded and applied to the mesh

---

## Transparency

When `Transparent` is enabled on a material, the rendering pipeline changes:

### Transparent Rendering Flow
```
Opaque Pass (front-to-back, depth test enabled, depth write ON)
    │ • All opaque objects rendered first
    │ • Establishes the depth buffer for correct occlusion
    │
    ▼
Transparent Pass (back-to-front, blending enabled, depth write OFF)
    │ • Transparent objects sorted by distance from camera
    │ • Alpha blending: SRC_ALPHA, ONE_MINUS_SRC_ALPHA
    │ • Depth reading is enabled but writing is disabled
    │ • Objects behind transparent surfaces show through
```

### Alpha Cutoff
`AlphaCutoff` discards pixels with alpha below the threshold. This is useful for:
- **Foliage** — tree leaves, grass blades (hard edges, no blending)
- **Fences/Gates** — chain-link, iron bars
- **Decals** — stickers, labels with transparent backgrounds

The alpha test happens in the fragment shader: `if (color.a < uAlphaCutoff) discard;`

---

## Built-In Textures

### Glass Textures
Located in `Standard Assets/Glass/`:

| File | Description |
|------|-------------|
| `glass_plate_albedo.png` | Glass base color (slightly blue-tinted) |
| `glass_plate_opacity.png` | Glass transparency map (white = opaque, black = transparent) |
| `simple_alpha_square_Specular.png` | Specular highlight map for glass |

### Skybox Textures
**47 equirectangular sky images** in `Standard Assets/Skybox/`:
- Named `sky_01_2k.png` through `sky_47_2k.png`
- Resolution: 2K equirectangular projection
- Variety: Daytime, sunset, overcast, night, space, alien environments
- Assign to the Skybox component's `TexturePath` property

### Planet ground textures
Shipped in `Standard Assets/Planet Textures/` for the starter **`PlanetBiomes.biomegraph`** (Landscape Ground Pack albedos/normals, rock, and volcanic sets). Biome layer paths in that graph use:

`Assets/Standard Assets/Planet Textures/<filename>`

After **Include standard assets in new projects**, these files live under the project's `Assets/Standard Assets/Planet Textures/`. Custom biome graphs should reference project-relative paths the same way — not absolute paths to another machine's Assets folder.

See [Planet System — Shipped graph and textures](13_Planet_System.md#shipped-graph-and-textures-standard-assets).

---

## Model Import Materials

When importing 3D models (FBX, OBJ, glTF), materials are extracted and converted automatically:

### Import Process
1. **AssimpNet** extracts material properties from the model file (colors, textures, PBR values)
2. The engine creates `Material` instances with appropriate settings:
   - **Base color** extracted from the diffuse color property
   - **Near-black override** — if the imported base color is near-black (common in FBX exports), it's overridden to white
   - **Transparency** detected from opacity maps or alpha channels
3. **Textures** are mapped to the correct slots:
   - Assimp texture types → engine usage mapping (Diffuse → Albedo, Normals → Normal, etc.)
   - **Path resolution** — tries multiple paths: relative to model, filename search, project Assets folder
   - **Embedded textures** — extracted from model files and saved to disk as separate image files
4. **Filename pattern guessing** — texture usage is guessed from filename patterns when Assimp metadata is insufficient:
   - `_col`, `_color`, `_albedo`, `_diffuse` → Albedo
   - `_nrm`, `_normal`, `_norm` → Normal
   - `_rough`, `_roughness` → Roughness
   - `_met`, `_metallic` → Metallic
   - `_ao`, `_occlusion` → Occlusion
5. **Material files** are saved as `.material` files next to the imported model

### Multi-Material Objects
Models with multiple materials create multiple child GameObjects, one per material group:
```
ImportedModel (parent)
├── Part_0 (MeshFilter + MeshRenderer + MeshCollider)
│   └── Material: Assets/Materials/ModelName_Material0.material
├── Part_1 (MeshFilter + MeshRenderer + MeshCollider)
│   └── Material: Assets/Materials/ModelName_Material1.material
└── Part_2 (MeshFilter + MeshRenderer + MeshCollider)
    └── Material: Assets/Materials/ModelName_Material2.material
```

---

## Material Warm-Up (MaterialRebind)

After scenes load or play mode starts, materials may need time to resolve due to the asynchronous nature of texture loading.

### MaterialRebind.RepairScene()
Runs for **several frames** after scene changes:

1. Scans all `MeshRenderer` components in the scene
2. Finds components with null or unresolved materials
3. Resolves `MaterialPath` references to loaded `Material` objects
4. Retries loading deferred textures that weren't ready on initial load
5. Ensures all materials have valid GPU textures before rendering

**Gameplay imports:** runtime code that attaches a single model (hand tools, pickups) should call `MeshRenderer.ResolveMaterials()` **only on that hierarchy**. Avoid `MaterialRebind.MarkDirty()` / `RepairScene()` there — a full-scene pass re-resolves every renderer and can stomp planet vegetation materials that were configured at spawn (alpha-cutout foliage, bound albedo, `CastShadows` overrides).

`MaterialUtil.EnsureOpaqueFoliageCutout` also skips applying a foliage alpha cutoff when the albedo path is an inventory icon under `Icons/` or `Icon/`.

This system handles:
- **Async texture loading** — textures may not be decoded on the first frame
- **Scene transitions** — materials may be invalidated when switching scenes
- **Play/Stop** — material state is restored from snapshots after play mode
- **Missing materials** — falls back to `DefaultMaterial()` (white, unlit)

---

## Terrain Materials

Terrain uses a separate material system based on splatmaps — see the [Terrain System](05_Terrain_System.md) document for full details.

Key differences from standard materials:
- **Splatmap-based blending** — up to 8 texture layers weighted per-vertex
- **Per-layer tiling** — independent UV repetition scale per layer
- **Triplanar projection** — prevents stretching on steep cliff faces
- **Dedicated shader** — the Terrain shader handles splatmap sampling and layer blending
- **Per-layer roughness / metallic** — splat weights blend `uRough0..7` / `uMetal0..7` into Cook-Torrance on flat terrain (planet biomes use dielectric defaults + weather roughness)

---

## Water Materials

Water surfaces use a specialized material system — see the Water component in the [Components Reference](03_Components_Reference.md).

Key features:
- **Gerstner wave displacement** computed in the vertex shader
- **Fresnel-based transparency** — angle-dependent see-through vs reflection
- **Foam rendering** on wave crests
- **Sky reflection** for realistic surface appearance

---

## Shader Graph Materials

Materials can use shaders from **Shader Graph v2**, hand-written **Surface** `.shader` files, or explicit `VERTEX`/`FRAGMENT` `.shader` files instead of the built-in Standard shader.

### Using a Shader Graph
1. Open **Window → Shader Editor** (or double-click a `.shadergraph`)
2. Wire **Shader Graph v2** nodes (Property, Split, Combine, UV Transform, Time, Blend, plus the original Output / Texture / Math / Fresnel / Noise set)
3. Set **Queue / Cull / Lighting** on the toolbar (maps to `RenderState` on the compiled `.shader`)
4. **Compile & Save** writes a unified **`Surface` `.shader`** asset (not raw GLSL strings)
5. Reference that `.shader` from a `.material` (`shader` field) or assign via the Inspector

The graph JSON (`.shadergraph`) is the source; the compiled `.shader` is what `ShaderLibrary` loads at runtime.

### Custom .shader Files
- **`PROPERTIES`** — declared uniforms become Inspector + `MaterialPropertyBag` keys
- **`Surface { void surf(...) }`** — preferred; engine expands to Forward, deferred GBuffer, and Shadow passes
- **`VERTEX` / `FRAGMENT`** — full manual GLSL when you need low-level control
- **`RenderState`** — opaque / alpha-test / transparent queue, cull mode, ZWrite, PBR vs unlit
- Example: `Standard Assets/Shader/Steel PBR.shader` — Cook-Torrance Surface shader

### Built-In Shader Graph Assets
| File | Style |
|------|-------|
| `Steel PBR.shadergraph` | Metallic steel surface |
| `Crystalline Nebula.shadergraph` | Animated nebula effect |
| `Neon Emissive.shadergraph` | Bright neon glow |
| `Matte Concrete.shadergraph` | Rough concrete |
| `Gold Mirror.shadergraph` | Highly reflective gold |
| `Blue Fresnel Glow.shadergraph` | Edge glow effect |
| `Shiny Red Metal.shadergraph` | Polished red metal |

---

## Texture Formats and GPU Details

| Format | GL Internal | Usage |
|--------|-------------|-------|
| RGBA8 | `GL_RGBA8` | Standard color textures (albedo, normal, etc.) |
| RGBA32F | `GL_RGBA32F` | Float textures (terrain splatmaps) |
| Depth24 | `GL_DEPTH_COMPONENT24` | Shadow map depth textures |

### GPU Texture Management
- Each GL context (SceneView, GameView) maintains its own texture cache
- Textures are uploaded on first use (lazy initialization)
- `ResourceCache` prevents duplicate GPU uploads for shared textures
- Terrain splatmaps use per-context versioning for independent uploads
- A 1x1 white fallback texture is always available for missing textures
