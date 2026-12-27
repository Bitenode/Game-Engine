#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>Projection axis for decals.</summary>
    public enum DecalProjection { Forward, Up, Down }

    /// <summary>
    /// Decal component — projects a texture onto nearby surfaces.
    /// Used for bullet holes, blood splatters, dirt, scorch marks, etc.
    /// Decals are rendered as projected quads in the deferred or forward pass.
    /// </summary>
    [Require(typeof(MeshFilter), typeof(MeshRenderer))]
    [ComponentCategory("Rendering")]
    public sealed class Decal : Behavior
    {
        // ── Appearance ──
        private string _texturePath = "";
        private float _width = 1f;
        private float _height = 1f;

        [Persist]
        [AssetPath(AssetPathKind.Image, DialogTitle = "Import Decal Texture")]
        public string TexturePath
        {
            get => _texturePath;
            set { if (_texturePath != value) { _texturePath = value; ApplyDecalMaterial(); } }
        }
        [Persist] public float Width
        {
            get => _width;
            set { if (_width != value) { _width = value; _meshBuilt = false; BuildDecalMesh(); } }
        }
        [Persist] public float Height
        {
            get => _height;
            set { if (_height != value) { _height = value; _meshBuilt = false; BuildDecalMesh(); } }
        }
        [Persist] public float Depth { get; set; } = 0.5f;        // projection depth
        [Persist] public SN.Vector4 Color { get; set; } = SN.Vector4.One;
        [Persist, Range(0f, 1f)] public float Opacity { get; set; } = 1f;

        // ── Projection ──
        [Persist] public DecalProjection Projection { get; set; } = DecalProjection.Forward;
        [Persist, Range(0f, 90f)] public float AngleFade { get; set; } = 60f;     // fade at steep angles (degrees)

        // ── G-buffer decals (Project Quality "G-buffer decals", deferred path) ──
        /// <summary>How far the decal pulls the surface roughness towards <see cref="Roughness"/> (0 = keep the surface's).</summary>
        [Persist, Range(0f, 1f)] public float RoughnessBlend { get; set; } = 0f;
        [Persist, Range(0f, 1f)] public float Roughness { get; set; } = 0.6f;
        /// <summary>Bump from the decal texture's luminance applied to the surface normal (0 = keep the surface normal).</summary>
        [Persist, Range(0f, 4f)] public float BumpStrength { get; set; } = 0f;

        /// <summary>True when the G-buffer pass has to rewrite normal/roughness for this decal.</summary>
        public bool ModifiesNormalOrRoughness => RoughnessBlend > 0.001f || BumpStrength > 0.001f;

        // ── Lifetime ──
        [Persist] public float Lifetime { get; set; } = 0f;       // 0 = infinite
        [Persist] public float FadeOutTime { get; set; } = 1f;    // fade out over last N seconds

        /// <summary>
        /// Project onto the scene depth inside a Width×Height×Depth box (alpha blended; opacity, lifetime and
        /// angle fade apply per pixel). Off, or where the view target has no depth texture, the flat quad is drawn.
        /// </summary>
        [Persist] public bool Projected
        {
            get => _projected;
            set { if (_projected != value) { _projected = value; SyncRendererFlags(); } }
        }
        private bool _projected = true;

        // ── Runtime ──
        private float _age;
        private bool _meshBuilt;
        private string? _loadedTexPath;   // track which texture we loaded

        /// <summary>Decal texture shared through the path cache (null = solid color).</summary>
        public Texture2D? LoadedTexture { get; private set; }

        /// <summary>Current opacity including fade-out.</summary>
        public float EffectiveOpacity => ComputeOpacity(Opacity, Lifetime, _age, FadeOutTime);

        /// <summary>Opacity after the lifetime fade-out (<paramref name="lifetime"/> &lt;= 0 = infinite).</summary>
        public static float ComputeOpacity(float opacity, float lifetime, float age, float fadeOutTime)
        {
            if (lifetime <= 0f) return opacity;
            float remaining = lifetime - age;
            if (remaining <= 0f) return 0f;
            if (fadeOutTime > 0f && remaining < fadeOutTime)
                return opacity * (remaining / fadeOutTime);
            return opacity;
        }

        /// <summary>
        /// Opacity multiplier for a surface whose normal makes cosine <paramref name="facing"/> with the projection
        /// axis: 1 within <paramref name="angleFadeDeg"/>, then linear to 0 at 90° (mirrors <c>Decal.frag.glsl</c>).
        /// </summary>
        public static float AngleFadeFactor(float facing, float angleFadeDeg)
        {
            if (angleFadeDeg <= 0.01f) return 1f;
            float limit = MathF.Cos(Math.Clamp(angleFadeDeg, 0f, 90f) * MathF.PI / 180f);
            facing = Math.Clamp(MathF.Abs(facing), 0f, 1f);
            if (limit <= 1e-4f || facing >= limit) return 1f;
            return facing / limit;
        }

        /// <summary>
        /// Box (unit cube → world) for the projected pass, the UV axis (0 = local XY / project along Z,
        /// 1 = local XZ / project along Y) and the world projection axis.
        /// </summary>
        public bool TryGetProjector(out SN.Matrix4x4 boxToWorld, out int projAxis, out SN.Vector3 worldAxis)
        {
            boxToWorld = SN.Matrix4x4.Identity;
            projAxis = Projection == DecalProjection.Forward ? 0 : 1;
            worldAxis = SN.Vector3.UnitZ;
            if (gameObject == null) return false;
            float depth = MathF.Max(Depth, 0.01f);
            var size = projAxis == 0
                ? new SN.Vector3(Width, Height, depth)
                : new SN.Vector3(Width, depth, Height);
            if (MathF.Abs(size.X) < 1e-5f || MathF.Abs(size.Y) < 1e-5f || MathF.Abs(size.Z) < 1e-5f) return false;
            var world = SceneGraphUtil.AccumulateWorld(gameObject);
            boxToWorld = SN.Matrix4x4.CreateScale(size) * world;
            var axis = SN.Vector3.TransformNormal(projAxis == 0 ? SN.Vector3.UnitZ : SN.Vector3.UnitY, world);
            if (axis.LengthSquared() < 1e-12f) return false;
            worldAxis = SN.Vector3.Normalize(axis);
            return true;
        }

        void SyncRendererFlags()
        {
            if (gameObject == null) return;
            var mr = GetComponent<MeshRenderer>();
            if (mr != null) mr.DrawnByDecalPass = _projected;
        }

        // ── Registry ──
        private static readonly List<Decal> _all = new(32);
        public static IReadOnlyList<Decal> AllDecals => _all;

        public override void OnEnable()
        {
            base.OnEnable();
            if (!_all.Contains(this)) _all.Add(this);
            BuildDecalMesh();
            ApplyDecalMaterial();
        }

        public override void OnDisable()
        {
            _all.Remove(this);
            base.OnDisable();
        }

        public override void Awake()
        {
            BuildDecalMesh();
            ApplyDecalMaterial();
        }

        public override void Update()
        {
            if (Lifetime > 0f)
            {
                _age += Time.deltaTime;
                if (_age >= Lifetime)
                {
                    // Auto-destroy when lifetime expires
                    if (gameObject != null)
                        SceneService.Destroy(gameObject);
                }
            }

            // Rebuild mesh / reload texture if something changed
            if (!_meshBuilt) BuildDecalMesh();
            if (_loadedTexPath != TexturePath) ApplyDecalMaterial();
            ApplyDecalAppearance();
        }

        /// <summary>Mark for mesh rebuild.</summary>
        public void MarkDirty()
        {
            _meshBuilt = false;
            _loadedTexPath = null;   // force texture reload
            ClearTextureCache();
            BuildDecalMesh();
            ApplyDecalMaterial();
            SceneService.NotifyChanged();
        }

        /// <summary>
        /// Build a quad mesh for the decal, oriented based on the Projection setting.
        /// Forward: quad in XY plane (facing -Z), for walls/forward surfaces.
        /// Up: quad in XZ plane (facing +Y), for floors/ground.
        /// Down: quad in XZ plane (facing -Y), for ceilings.
        /// Depth offsets the quad along the projection normal to prevent z-fighting.
        /// </summary>
        void BuildDecalMesh()
        {
            if (gameObject == null) return;
            _meshBuilt = true;
            var mf = GetComponent<MeshFilter>();
            if (mf == null) return;

            float hw = Width * 0.5f;
            float hh = Height * 0.5f;
            float depthOffset = Depth * 0.01f; // small offset along normal to prevent z-fighting

            SN.Vector3[] verts;
            SN.Vector3[] normals;
            SN.Vector2[] uvs;

            switch (Projection)
            {
                case DecalProjection.Up:
                    // Quad in XZ plane, facing +Y (for ground/floors)
                    verts = new SN.Vector3[]
                    {
                        new(-hw, depthOffset, -hh),
                        new( hw, depthOffset, -hh),
                        new( hw, depthOffset,  hh),
                        new(-hw, depthOffset,  hh),
                    };
                    normals = new SN.Vector3[] { SN.Vector3.UnitY, SN.Vector3.UnitY, SN.Vector3.UnitY, SN.Vector3.UnitY };
                    uvs = new SN.Vector2[] { new(0, 1), new(1, 1), new(1, 0), new(0, 0) };
                    break;

                case DecalProjection.Down:
                    // Quad in XZ plane, facing -Y (for ceilings)
                    verts = new SN.Vector3[]
                    {
                        new(-hw, -depthOffset,  hh),
                        new( hw, -depthOffset,  hh),
                        new( hw, -depthOffset, -hh),
                        new(-hw, -depthOffset, -hh),
                    };
                    normals = new SN.Vector3[] { -SN.Vector3.UnitY, -SN.Vector3.UnitY, -SN.Vector3.UnitY, -SN.Vector3.UnitY };
                    uvs = new SN.Vector2[] { new(0, 0), new(1, 0), new(1, 1), new(0, 1) };
                    break;

                case DecalProjection.Forward:
                default:
                    // Quad in XY plane, facing -Z (for walls, forward projection)
                    verts = new SN.Vector3[]
                    {
                        new(-hw, -hh, depthOffset),
                        new( hw, -hh, depthOffset),
                        new( hw,  hh, depthOffset),
                        new(-hw,  hh, depthOffset),
                    };
                    normals = new SN.Vector3[] { -SN.Vector3.UnitZ, -SN.Vector3.UnitZ, -SN.Vector3.UnitZ, -SN.Vector3.UnitZ };
                    uvs = new SN.Vector2[] { new(0, 1), new(1, 1), new(1, 0), new(0, 0) };
                    break;
            }

            var tris = new int[] { 0, 2, 1, 0, 3, 2 };
            var lines = new int[] { 0, 1, 1, 2, 2, 3, 3, 0 };

            mf.Mesh = new Mesh(verts, lines, tris) { Normals = normals, UVs = uvs };
        }

        /// <summary>Apply Color, Opacity, lifetime fade, and AngleFade to the MeshRenderer.</summary>
        void ApplyDecalAppearance()
        {
            var mr = GetComponent<MeshRenderer>();
            if (mr == null) return;

            float opacity = Math.Clamp(EffectiveOpacity, 0f, 1f);
            var cam = CameraService.MainOrFirst();
            if (cam?.gameObject != null && AngleFade > 0.01f)
            {
                var camPos = cam.gameObject.Transform.Position;
                var myPos = Transform.Position;
                var toCam = new SN.Vector3((float)(camPos.X - myPos.X), (float)(camPos.Y - myPos.Y), (float)(camPos.Z - myPos.Z));
                if (toCam.LengthSquared() > 1e-8f)
                {
                    toCam = SN.Vector3.Normalize(toCam);
                    SN.Vector3 n = Projection switch
                    {
                        DecalProjection.Up => SN.Vector3.UnitY,
                        DecalProjection.Down => -SN.Vector3.UnitY,
                        _ => -SN.Vector3.UnitZ
                    };
                    float facing = Math.Clamp(SN.Vector3.Dot(n, toCam), 0f, 1f);
                    float limit = MathF.Cos(Math.Clamp(AngleFade, 0f, 90f) * MathF.PI / 180f);
                    if (facing < limit)
                        opacity *= facing / Math.Max(limit, 1e-4f);
                }
            }

            byte r = (byte)Math.Clamp((int)(Color.X * 255f), 0, 255);
            byte g = (byte)Math.Clamp((int)(Color.Y * 255f), 0, 255);
            byte b = (byte)Math.Clamp((int)(Color.Z * 255f), 0, 255);
            byte a = (byte)Math.Clamp((int)(Color.W * opacity * 255f), 0, 255);
            mr.Color = Avalonia.Media.Color.FromArgb(a, r, g, b);
            if (mr.Material != null)
                mr.Material.BaseColor = mr.Color;
        }

        /// <summary>Create a fresh material with the decal's own texture so it doesn't share another object's material.</summary>
        void ApplyDecalMaterial()
        {
            // Guard: don't run if not attached to a GameObject yet
            if (gameObject == null) return;

            _loadedTexPath = TexturePath;

            var mr = GetComponent<MeshRenderer>();
            if (mr == null) return;

            // Clear any persisted material paths so MaterialRebind won't overwrite our material
            mr.MaterialPaths.Clear();
            mr.ResolvedMaterials.Clear();

            // Always give the decal its own clean material
            // Opaque + AlphaCutoff = cutout mode: shader discards transparent pixels
            // without the renderer overriding our settings for blended transparency
            var mat = new Material
            {
                Name = "Decal",
                Transparent = false,
                AlphaCutoff = 0.1f,    // discard transparent background pixels
                Lit = false,
                BaseColor = Avalonia.Media.Color.FromArgb(255, 255, 255, 255)
            };

            LoadedTexture = GetCachedTexture(TexturePath);
            if (LoadedTexture != null)
            {
                mat.Textures.Add(new RuntimeTexSlot
                {
                    Texture = LoadedTexture,
                    Usage = "Albedo",
                    SourcePath = TexturePath
                });
            }

            mr.Material = mat;
            mr.DoubleSided = true;
            mr.CastShadows = false;
            mr.DrawnByDecalPass = _projected;
            ApplyDecalAppearance();
        }

        /// <summary>Shared texture for <paramref name="path"/> (see <see cref="TexturePathCache"/>).</summary>
        public static Texture2D? GetCachedTexture(string? path) => TexturePathCache.Get(path);

        /// <summary>Drop cached textures (e.g. after re-importing an image).</summary>
        public static void ClearTextureCache() => TexturePathCache.Clear();

        /// <summary>
        /// Spawn a decal at a hit point facing the given normal.
        /// Convenience factory method for script use.
        /// </summary>
        public static Decal Spawn(SN.Vector3 position, SN.Vector3 normal, string texturePath,
            float width = 0.5f, float height = 0.5f, float lifetime = 10f)
        {
            var go = new GameObject("Decal");
            go.Transform.Position = new Vector3(position.X, position.Y, position.Z);

            // Orient to face along the normal
            float yaw = MathF.Atan2(normal.X, normal.Z) * (180f / MathF.PI);
            float pitch = MathF.Asin(-normal.Y) * (180f / MathF.PI);
            go.Transform.Rotation = new Vector3(pitch, yaw, 0);

            // Offset slightly along normal to prevent z-fighting
            go.Transform.Position = new Vector3(
                position.X + normal.X * 0.01f,
                position.Y + normal.Y * 0.01f,
                position.Z + normal.Z * 0.01f);

            var decal = new Decal
            {
                TexturePath = texturePath,
                Width = width,
                Height = height,
                Lifetime = lifetime
            };
            go.AddBehavior(decal);

            SceneService.Add(go);
            return decal;
        }
    }
}
