#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Silk.NET.OpenGL;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core.Rendering.Temporal;
using SN = System.Numerics;

namespace Game_Engine.Core
{
    /// <summary>
    /// GPU scene renderer. Traverses the scene graph and issues OpenGL draw calls.
    /// Replaces the old CPU-based rasterizer pipeline.
    /// </summary>
    public static class SceneRenderer
    {
        private static int s_viewRenderActive;

        static SceneRenderer()
        {
            ProjectService.ProjectClosed += ClearProjectManagedCaches;
        }

        static void ClearProjectManagedCaches()
        {
            s_layerTextureCache.Clear();
            _boundBiomeTex2D = null;
            _boundBiomeUnderTex2D = null;
            _boundBiomePaths = null;
            _boundBiomeUnderPaths = null;
            _cachedTiling = null;
            _cachedUnderTiling = null;
            _cachedBaseColor = null;
            _cachedUnderColor = null;
            _cachedHasUnder = null;
            s_biomeTexSets.Clear();
            _biomeTexDirty = true;
            ClearMeshMetadata();
        }

        /// <summary>
        /// Scene View sets this while Play is running so weather particles are not drawn twice.
        /// Game View leaves it false. Trees/grass stay visible in both views.
        /// </summary>
        [ThreadStatic] public static bool SkipPlanetVegetationDraws;
        /// <summary>Scene-view play/orbit: skip the extra atmosphere + cloud planet passes.</summary>
        [ThreadStatic] public static bool SkipPlanetAtmosphereClouds;
        /// <summary>Skip drawing every planet leaf into the shadow map (orbit / play Scene view).</summary>
        [ThreadStatic] public static bool SkipPlanetLeafShadows;
        [ThreadStatic] private static bool s_suppressEnvMap;

        /// <summary>
        /// When true, forward/deferred lighting shaders output linear HDR radiance
        /// (skipping in-shader Reinhard) for single-pass Bloom + Tone Mapping in PostProcess.
        /// Defaults to false so LDR targets (cubemaps, previews, RGBA8 fallback) tone-map safely.
        /// </summary>
        public static bool HdrOutputActive { get; set; }

        /// <summary>sRGB-decode an authored 0-1 color in place when the project renders in Linear color space.</summary>
        internal static void ToShaderColor(ref float r, ref float g, ref float b)
        {
            if (!ProjectQualitySettings.LinearActive) return;
            r = ProjectQualitySettings.SrgbToLinear(r);
            g = ProjectQualitySettings.SrgbToLinear(g);
            b = ProjectQualitySettings.SrgbToLinear(b);
        }

        /// <summary>Active rendering debug view mode (Lit, Wireframe, Albedo, Normals, etc.).</summary>
        public static RenderDebugMode DebugViewMode { get; set; } = RenderDebugMode.Lit;

        /// <summary>True when DebugViewMode outputs raw [0,1] diagnostic data that should bypass HDR tone mapping.</summary>
        public static bool IsDiagnosticDebugView =>
            DebugViewMode is RenderDebugMode.Albedo
                or RenderDebugMode.Normals
                or RenderDebugMode.Roughness
                or RenderDebugMode.Metallic
                or RenderDebugMode.Depth
                or RenderDebugMode.SSAO;

        public static bool TryBeginViewRender()
            => Interlocked.CompareExchange(ref s_viewRenderActive, 1, 0) == 0;

        public static void EndViewRender()
            => Volatile.Write(ref s_viewRenderActive, 0);

        // ---------- Render context for custom shader support ----------
        /// <summary>
        /// Bundles per-frame render state so DrawMeshItem can set uniforms on custom shaders.
        /// </summary>
        private struct RenderContext
        {
            public SN.Matrix4x4 View;
            public SN.Matrix4x4 Proj;
            public SN.Vector3 CamPos;
            public SN.Vector3 LightDir;
            public SN.Vector3 LightColor;
            public float DiffuseK;
            public float Ambient;
            public SN.Matrix4x4 ShadowVP;
            public GPUFramebuffer? ShadowFBO;
            public CascadedShadowMap? CascadedShadow;
            public SN.Vector3 SunShineDir;
            public ShaderProgram StandardShader;
            public ResourceCache Cache;
            public GlobalUniforms Globals;
            public bool IsES;
            /// <summary>When true, skip custom shader detection and always use the standard shader.</summary>
            public bool ForceStandardShader;
            /// <summary>Planet vegetation forward pass: imported trees get sun/weather/wind.</summary>
            public bool PlanetFoliagePass;
            /// <summary>Standard shader draws pick their own point/spot lights (<c>uFwdLightMode = 1</c>).</summary>
            public bool ForwardLights;
            /// <summary>G-buffer pass with the <c>MOTION_VECTORS</c> program: draws set previous-frame transforms.</summary>
            public bool MotionVectors;
            /// <summary>Which Standard-style program family this pass draws with.</summary>
            public StandardDrawPass DrawPass;
        }

        static int BoneUniformLimit(bool isES) => isES ? 48 : SkeletonLimits.MaxBones;

        static float PlanetGroundQuality()
            => ProjectQualitySettings.Current.Level switch
            {
                QualityLevel.Low => 0f,
                QualityLevel.Medium => 1f,
                QualityLevel.High => 2f,
                _ => 3f,
            };

        // ---------- Frustum culling ----------
        private struct Sphere { public SN.Vector3 Center; public float Radius; }
        private static readonly Dictionary<Mesh, Sphere> s_meshSpheres = new(1024);
        private static readonly object s_meshSphereGate = new();

        /// <summary>Periodic cleanup counter to evict orphaned mesh sphere entries.</summary>
        private static int s_sphereCleanupCounter;

        /// <summary>World-space bounding sphere (xyz = center, w = radius) of <paramref name="m"/> under <paramref name="world"/>.</summary>
        internal static SN.Vector4 MeshWorldSphere(Mesh m, in SN.Matrix4x4 world)
        {
            var s = GetMeshSphere(m);
            var c = SN.Vector3.Transform(s.Center, world);
            float sx = new SN.Vector3(world.M11, world.M12, world.M13).Length();
            float sy = new SN.Vector3(world.M21, world.M22, world.M23).Length();
            float sz = new SN.Vector3(world.M31, world.M32, world.M33).Length();
            return new SN.Vector4(c, s.Radius * Math.Max(sx, Math.Max(sy, sz)));
        }

        private static Sphere GetMeshSphere(Mesh m)
        {
            lock (s_meshSphereGate)
                if (s_meshSpheres.TryGetValue(m, out var cached))
                    return cached;

            var vtx = m.Vertices;
            if (vtx == null || vtx.Length == 0)
                return new Sphere { Center = SN.Vector3.Zero, Radius = 0f };

            SN.Vector3 c = SN.Vector3.Zero;
            for (int i = 0; i < vtx.Length; i++) c += vtx[i];
            c /= vtx.Length;

            float r2 = 0f;
            for (int i = 0; i < vtx.Length; i++)
            {
                var d = vtx[i] - c;
                float d2 = d.X * d.X + d.Y * d.Y + d.Z * d.Z;
                if (d2 > r2) r2 = d2;
            }

            var s = new Sphere { Center = c, Radius = (float)Math.Sqrt(r2) };
            lock (s_meshSphereGate)
            {
                s_meshSpheres[m] = s;

                // Emergency cap; normal mesh retirement removes entries immediately.
                if (++s_sphereCleanupCounter > 500 && s_meshSpheres.Count > 2048)
                {
                    s_meshSpheres.Clear();
                    s_sphereCleanupCounter = 0;
                }
            }
            return s;
        }

        public static void ReleaseMeshMetadata(Mesh mesh)
        {
            lock (s_meshSphereGate)
                s_meshSpheres.Remove(mesh);
        }

        public static void ClearMeshMetadata()
        {
            lock (s_meshSphereGate)
            {
                s_meshSpheres.Clear();
                s_sphereCleanupCounter = 0;
            }
        }

        private struct Plane { public float A, B, C, D; }

        // Reusable per-frame buffers to avoid GC pressure
        [ThreadStatic] private static Plane[]? s_planes;
        [ThreadStatic] private static List<DrawItem>? s_opaqueItems;
        [ThreadStatic] private static List<DrawItem>? s_transparentItems;
        [ThreadStatic] private static Plane[]? s_shadowPlanes;

        private static void ExtractFrustumPlanes(in SN.Matrix4x4 viewProj, Plane[] planes)
        {
            planes[0] = new Plane { A = viewProj.M14 + viewProj.M11, B = viewProj.M24 + viewProj.M21, C = viewProj.M34 + viewProj.M31, D = viewProj.M44 + viewProj.M41 };
            planes[1] = new Plane { A = viewProj.M14 - viewProj.M11, B = viewProj.M24 - viewProj.M21, C = viewProj.M34 - viewProj.M31, D = viewProj.M44 - viewProj.M41 };
            planes[2] = new Plane { A = viewProj.M14 + viewProj.M12, B = viewProj.M24 + viewProj.M22, C = viewProj.M34 + viewProj.M32, D = viewProj.M44 + viewProj.M42 };
            planes[3] = new Plane { A = viewProj.M14 - viewProj.M12, B = viewProj.M24 - viewProj.M22, C = viewProj.M34 - viewProj.M32, D = viewProj.M44 - viewProj.M42 };
            planes[4] = new Plane { A = viewProj.M13, B = viewProj.M23, C = viewProj.M33, D = viewProj.M43 };
            planes[5] = new Plane { A = viewProj.M14 - viewProj.M13, B = viewProj.M24 - viewProj.M23, C = viewProj.M34 - viewProj.M33, D = viewProj.M44 - viewProj.M43 };

            for (int i = 0; i < 6; i++)
            {
                float invLen = 1f / (float)Math.Sqrt(
                    planes[i].A * planes[i].A + planes[i].B * planes[i].B + planes[i].C * planes[i].C);
                planes[i].A *= invLen; planes[i].B *= invLen; planes[i].C *= invLen; planes[i].D *= invLen;
            }
        }

        private static bool SphereInsideFrustum(ref Sphere s, in SN.Matrix4x4 world, Plane[] planes)
        {
            SN.Vector3 cW = SN.Vector3.Transform(s.Center, world);
            float sx = new SN.Vector3(world.M11, world.M12, world.M13).Length();
            float sy = new SN.Vector3(world.M21, world.M22, world.M23).Length();
            float sz = new SN.Vector3(world.M31, world.M32, world.M33).Length();
            float rW = s.Radius * Math.Max(sx, Math.Max(sy, sz));

            for (int i = 0; i < 6; i++)
            {
                float d = planes[i].A * cW.X + planes[i].B * cW.Y + planes[i].C * cW.Z + planes[i].D;
                if (d < -rW) return false;
            }
            return true;
        }

        /// <summary>True while gathering for a pass whose target takes projected decals (their quads are skipped).</summary>
        [ThreadStatic] static bool s_projectedDecalPass;

        /// <summary>
        /// Pairs a <see cref="MeshFilter"/> with the next <see cref="MeshRenderer"/> on the same GameObject.
        /// Skinned meshes require <see cref="SkinnedMeshRenderer"/> so <c>uBones</c> are set; a plain
        /// <see cref="MeshRenderer"/> listed earlier (e.g. user-added or paste order) must not win.
        /// </summary>
        private static bool TryPairMeshRendererForFilter(
            IList<Behavior> behaviors,
            ref int nextMR,
            Mesh? mesh,
            out MeshRenderer? mr)
        {
            mr = null;
            int start = nextMR;

            if (mesh?.HasBones == true)
            {
                for (int j = start; j < behaviors.Count; j++)
                {
                    if (behaviors[j] is SkinnedMeshRenderer smr && smr.Enabled)
                    {
                        mr = smr;
                        nextMR = j + 1;
                        return true;
                    }
                }
            }

            for (int j = start; j < behaviors.Count; j++)
            {
                if (behaviors[j] is not MeshRenderer r || !r.Enabled)
                    continue;
                if (s_projectedDecalPass && r.DrawnByDecalPass)
                    continue;
                // Do not bind a SkinnedMeshRenderer to a non-skinned mesh — save it for a later MF with bones.
                if (mesh?.HasBones != true && r is SkinnedMeshRenderer)
                    continue;
                mr = r;
                nextMR = j + 1;
                return true;
            }

            return false;
        }

        // ---------- Draw item for sorting ----------
        private struct DrawItem
        {
            public float SortZ;
            public SN.Matrix4x4 World;
            public MeshFilter MF;
            public MeshRenderer MR;
            public Material? Mat;
            public bool IsTransparent;
            public Terrain? Terrain; // non-null when this mesh belongs to a terrain
            public Tree? Tree;       // non-null for vegetation (wind animation)
            public TreeLOD? TreeLOD;  // non-null for tree LOD management
            public Water? Water;      // non-null for water rendering
            public SkinnedMeshRenderer? Skinned; // non-null for GPU skinned meshes
        }

        // ---------- Automatic Static-Mesh GPU Instancing ----------
        /// <summary>
        /// When true, repeated opaque static meshes sharing the same (Mesh, Material) with count &gt;=
        /// <see cref="AutoInstancingMinBatchSize"/> are automatically batched into a single GPU-instanced
        /// draw call using <c>Standard.vert.glsl</c> (<c>uInstanced = 2</c>, full per-instance mat4).
        /// </summary>
        public static bool EnableAutoInstancing { get; set; } = true;

        /// <summary>Minimum number of identical opaque static draw items required to form a GPU-instanced batch.</summary>
        public static int AutoInstancingMinBatchSize { get; set; } = 4;

        private readonly record struct AutoInstBatchKey(
            Mesh Mesh,
            Material? Mat,
            byte ColorR,
            byte ColorG,
            byte ColorB,
            byte ColorA,
            bool DoubleSided,
            bool InvertFrontFace,
            bool ReceiveShadows);

        private sealed class AutoInstGpu
        {
            public GL Gl = null!;
            public uint Vbo;
            public int GpuCapacityFloats;
        }

        private static readonly Dictionary<object, AutoInstGpu> s_autoInstGpus = new();
        [ThreadStatic] private static Dictionary<AutoInstBatchKey, List<DrawItem>>? s_autoInstBuckets;
        [ThreadStatic] private static List<List<DrawItem>>? s_autoInstListPool;
        [ThreadStatic] private static List<AutoInstBatchKey>? s_autoInstBucketKeys;
        [ThreadStatic] private static float[]? s_autoInstMatrixScratch;

        public static void ReleaseAutoInstancingGpuFor(object gpuKey)
        {
            if (!s_autoInstGpus.Remove(gpuKey, out var gpu))
                return;
            try
            {
                if (gpu.Vbo != 0)
                    gpu.Gl.DeleteBuffer(gpu.Vbo);
            }
            catch { }
            gpu.Vbo = 0;
            gpu.GpuCapacityFloats = 0;
        }

        private static bool CanAutoInstance(in DrawItem item)
        {
            var mesh = item.MF?.Mesh;
            if (mesh == null || mesh.HasBones) return false;
            if (item.IsTransparent || item.Terrain != null || item.Skinned != null || item.Tree != null || item.Water != null)
                return false;
            var mat = item.Mat;
            if (mat != null)
            {
                if (mat.Transparent) return false;
                if (!string.IsNullOrWhiteSpace(mat.ShaderAssetPath)) return false;
            }
            return true;
        }

        private static void DrawOpaqueItemsWithAutoInstancing(
            GL gl,
            ShaderProgram shader,
            ResourceCache cache,
            List<DrawItem> opaqueItems,
            in RenderContext renderCtx,
            bool skipTerrainWithLayers,
            bool skipAllTerrain,
            bool isGBufferPass)
        {
            StandardMaterialDraw.BeginPass();
            s_passBoundProgram = null;
            int minBatch = Math.Max(2, AutoInstancingMinBatchSize);
            bool useInstancing = EnableAutoInstancing && opaqueItems.Count >= minBatch;

            if (!useInstancing)
            {
                for (int i = 0; i < opaqueItems.Count; i++)
                {
                    var item = opaqueItems[i];
                    if (skipAllTerrain && item.Terrain != null) continue;
                    if (skipTerrainWithLayers && item.Terrain != null && item.Terrain.Layers.Count > 0) continue;

                    if (isGBufferPass && IsDeferredSurfaceShader(item.Mat, out var absShaderPath, out var surfaceSchema))
                    {
                        var gbufSurface = CustomShaderCache.GetOrCompile(absShaderPath!, gl, ShaderPassType.GBuffer, renderCtx.IsES);
                        if (gbufSurface != null)
                        {
                            DrawSurfaceToGBuffer(gl, gbufSurface, surfaceSchema!, cache, item, in renderCtx);
                            StandardMaterialDraw.InvalidateBind();
                            s_passBoundProgram = null;
                            shader.Use();
                            continue;
                        }
                    }

                    DrawMeshItem(gl, shader, cache, item, in renderCtx);
                }
                renderCtx.StandardShader.Use();
                return;
            }

            var buckets = s_autoInstBuckets ??= new Dictionary<AutoInstBatchKey, List<DrawItem>>(64);
            var pool = s_autoInstListPool ??= new List<List<DrawItem>>(64);
            var keys = s_autoInstBucketKeys ??= new List<AutoInstBatchKey>(64);
            buckets.Clear();
            keys.Clear();

            try
            {
                for (int i = 0; i < opaqueItems.Count; i++)
                {
                    var item = opaqueItems[i];
                    if (skipAllTerrain && item.Terrain != null) continue;
                    if (skipTerrainWithLayers && item.Terrain != null && item.Terrain.Layers.Count > 0) continue;

                    if (isGBufferPass && IsDeferredSurfaceShader(item.Mat, out var absShaderPath, out var surfaceSchema))
                    {
                        var gbufSurface = CustomShaderCache.GetOrCompile(absShaderPath!, gl, ShaderPassType.GBuffer, renderCtx.IsES);
                        if (gbufSurface != null)
                        {
                            DrawSurfaceToGBuffer(gl, gbufSurface, surfaceSchema!, cache, item, in renderCtx);
                            StandardMaterialDraw.InvalidateBind();
                            s_passBoundProgram = null;
                            shader.Use();
                            continue;
                        }
                    }

                    if (!CanAutoInstance(in item)
                        || (renderCtx.MotionVectors && MotionVectorStore.Active is { Recording: true } mvs && mvs.Moved(item.MR, in item.World)))
                    {
                        DrawMeshItem(gl, shader, cache, item, in renderCtx);
                        continue;
                    }
                    if (renderCtx.MotionVectors)
                        MotionVectorStore.Active?.PreviousModel(item.MR, in item.World);

                    var c = item.MR.Color;
                    var key = new AutoInstBatchKey(
                        item.MF.Mesh!,
                        item.Mat,
                        c.R, c.G, c.B, c.A,
                        item.MR.DoubleSided,
                        item.MR.InvertFrontFace,
                        item.MR.ReceiveShadows);

                    if (!buckets.TryGetValue(key, out var list))
                    {
                        if (pool.Count > 0)
                        {
                            list = pool[pool.Count - 1];
                            pool.RemoveAt(pool.Count - 1);
                            list.Clear();
                        }
                        else
                        {
                            list = new List<DrawItem>(16);
                        }
                        buckets[key] = list;
                        keys.Add(key);
                    }
                    list.Add(item);
                }

                for (int k = 0; k < keys.Count; k++)
                {
                    var key = keys[k];
                    var list = buckets[key];
                    if (list.Count < minBatch)
                    {
                        for (int j = 0; j < list.Count; j++)
                            DrawMeshItem(gl, shader, cache, list[j], in renderCtx);
                    }
                    else
                    {
                        DrawAutoInstancedBatch(gl, shader, cache, key, list, in renderCtx, isGBufferPass);
                    }
                }
            }
            finally
            {
                for (int k = 0; k < keys.Count; k++)
                {
                    if (buckets.TryGetValue(keys[k], out var list))
                    {
                        list.Clear();
                        pool.Add(list);
                    }
                }
                buckets.Clear();
                keys.Clear();
            }
            renderCtx.StandardShader.Use();
        }

        private static unsafe void DrawAutoInstancedBatch(
            GL gl,
            ShaderProgram shader,
            ResourceCache cache,
            in AutoInstBatchKey key,
            List<DrawItem> items,
            in RenderContext ctx,
            bool isGBufferPass)
        {
            int count = items.Count;
            if (count <= 0) return;

            if (!key.Mesh.TangentsRequested && MeshTangents.VertexTangentsEnabled && MeshTangents.MaterialHasNormalMap(key.Mat))
                key.Mesh.RequestTangents();
            var gpuMesh = cache.GetMesh(key.Mesh);
            if (gpuMesh.IndexCount <= 0) return;

            shader = StandardMaterialDraw.SelectProgram(gl, shader, key.Mat, ctx.DrawPass, ctx.MotionVectors);
            var loc = StandardDrawLocations.For(shader);
            shader.Use();
            EnsureStandardPassState(gl, shader, in ctx);

            int needFloats = count * 16;
            var scratch = s_autoInstMatrixScratch ??= new float[Math.Max(needFloats, 16 * 64)];
            if (scratch.Length < needFloats)
            {
                scratch = new float[Math.Max(needFloats, scratch.Length * 2)];
                s_autoInstMatrixScratch = scratch;
            }

            for (int i = 0; i < count; i++)
            {
                var w = items[i].World;
                int o = i * 16;
                scratch[o + 0]  = w.M11; scratch[o + 1]  = w.M12; scratch[o + 2]  = w.M13; scratch[o + 3]  = w.M14;
                scratch[o + 4]  = w.M21; scratch[o + 5]  = w.M22; scratch[o + 6]  = w.M23; scratch[o + 7]  = w.M24;
                scratch[o + 8]  = w.M31; scratch[o + 9]  = w.M32; scratch[o + 10] = w.M33; scratch[o + 11] = w.M34;
                scratch[o + 12] = w.M41; scratch[o + 13] = w.M42; scratch[o + 14] = w.M43; scratch[o + 15] = w.M44;
            }

            if (!s_autoInstGpus.TryGetValue(cache, out var gpu))
            {
                gpu = new AutoInstGpu { Gl = gl, Vbo = gl.GenBuffer() };
                s_autoInstGpus[cache] = gpu;
            }

            gl.BindBuffer(BufferTargetARB.ArrayBuffer, gpu.Vbo);
            fixed (float* ptr = scratch)
            {
                if (needFloats > gpu.GpuCapacityFloats)
                {
                    int cap = Math.Max(needFloats, Math.Max(16 * 64, gpu.GpuCapacityFloats * 3 / 2));
                    gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(cap * sizeof(float)), null, BufferUsageARB.DynamicDraw);
                    gpu.GpuCapacityFloats = cap;
                }
                gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(needFloats * sizeof(float)), ptr);
            }

            shader.Use();
            if (!isGBufferPass)
            {
                if (ctx.CascadedShadow != null || ctx.ShadowFBO?.DepthTexture != null)
                    BindShadowMapsToShader(shader, ctx.ShadowFBO, ctx.CascadedShadow, 7);
                BindEnvMapToShader(gl, shader, ctx.CamPos, 12, secondUnit: 14);
                if (ctx.ForwardLights)
                {
                    // One light list for the whole batch: the union of the instance spheres.
                    var sum = SN.Vector3.Zero;
                    for (int i = 0; i < count; i++)
                        sum += new SN.Vector3(items[i].World.M41, items[i].World.M42, items[i].World.M43);
                    var center = sum / count;
                    float radius = 0f;
                    for (int i = 0; i < count; i++)
                    {
                        var instWorld = items[i].World;
                        WorldSphere(key.Mesh, in instWorld, out var c, out float instRadius);
                        radius = MathF.Max(radius, SN.Vector3.Distance(center, c) + instRadius);
                    }
                    ApplyForwardLights(shader, center, radius);
                }
                else
                {
                    shader.SetInt(loc.FwdLightMode, 0);
                }
            }

            var mat = key.Mat;
            float r = 1f, g2 = 1f, b = 1f, a = 1f;
            float roughness = 0.5f, metallic = 0f, alphaCutoff = 0f;
            if (mat != null)
            {
                r = mat.BaseColor.R / 255f;
                g2 = mat.BaseColor.G / 255f;
                b = mat.BaseColor.B / 255f;
                a = mat.BaseColor.A / 255f;
                roughness = mat.Roughness;
                metallic = mat.Metallic;
                alphaCutoff = mat.AlphaCutoff;
            }

            r *= key.ColorR / 255f;
            g2 *= key.ColorG / 255f;
            b *= key.ColorB / 255f;
            a *= key.ColorA / 255f;
            ToShaderColor(ref r, ref g2, ref b);

            if (key.DoubleSided)
                gl.Disable(EnableCap.CullFace);
            else
            {
                gl.Enable(EnableCap.CullFace);
                gl.CullFace(key.InvertFrontFace ? TriangleFace.Front : TriangleFace.Back);
            }

            ctx.Globals.UpdateAmbientIfChanged(ctx.Ambient);
            var instObject = ObjectDraw.Pack(
                SN.Matrix4x4.Identity, SN.Matrix4x4.Identity, SN.Matrix4x4.Identity,
                instanced: 2, hasBones: 0, vegetation: 0, rain: 0f, windStrength: 0f,
                wetness: 0f, snow: 0f, cloudiness: 0f, sunIntensity: 1f, prevWindTime: 0f);
            ObjectDraw.Upload(gl, shader, loc, in instObject);
            if (!isGBufferPass)
                SetPlanetPropFill(shader, ctx.CamPos);

            StandardMaterialDraw.BindSamplerUnits(shader);
            StandardMaterialDraw.TextureBindResult bound;
            if (!StandardMaterialDraw.TrySkipTextureBind(mat, out bound))
            {
                bound = StandardMaterialDraw.BindTextures(mat, cache);
                StandardMaterialDraw.RememberTextureBind(mat, in bound);
            }

            float emR = 0f, emG = 0f, emB = 0f, emI = 0f;
            if (mat != null && (mat.EmissiveIntensity > 0f || bound.HasEmissive))
            {
                var em = ProjectQualitySettings.ColorToShader(
                    mat.EmissiveColor.R, mat.EmissiveColor.G, mat.EmissiveColor.B);
                emR = em.X; emG = em.Y; emB = em.Z;
                emI = mat.EmissiveIntensity > 0f ? mat.EmissiveIntensity : 1f;
            }

            var matData = StandardMaterialDraw.Pack(
                r, g2, b, a, roughness, metallic, alphaCutoff, mat?.LumaClip ?? 0f,
                transparent: false, key.DoubleSided,
                bound.HasAlbedo, bound.HasOpacity, bound.HasNormal, mat?.NormalStrength ?? 1f,
                bound.HasSpec, bound.HasMetal, bound.HasRough, bound.HasAO, bound.HasEmissive,
                !key.ReceiveShadows,
                emR, emG, emB, emI);
            StandardMaterialDraw.Upload(gl, shader, in matData);

            try
            {
                gpuMesh.DrawInstancedMatrices(gpu.Vbo, count, 64);
                Profiler.CountBatch();
            }
            finally
            {
                var reset = ObjectDraw.Pack(
                    SN.Matrix4x4.Identity, SN.Matrix4x4.Identity, SN.Matrix4x4.Identity,
                    instanced: 0, hasBones: 0, vegetation: 0, rain: 0f, windStrength: 0f,
                    wetness: 0f, snow: 0f, cloudiness: 0f, sunIntensity: 1f, prevWindTime: 0f);
                ObjectDraw.Upload(gl, shader, loc, in reset);
            }
        }

        // ---------- Particle rendering ----------

        /// <summary>
        /// Render all active particle emitters as GPU-instanced billboard quads.
        /// Call after main scene rendering, before post-processing.
        /// </summary>
        public static void RenderParticles(
            GL gl,
            ShaderProgram particleShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            int viewportW = 0,
            int viewportH = 0,
            bool overlayPass = false,
            bool weatherOnly = false,
            bool skipWeather = false,
            GPUTexture? sceneDepth = null,
            GPUTexture? softDepth = null,
            ParticleResolutionFilter resolution = ParticleResolutionFilter.All,
            bool accumulate = false)
        {
            if (viewportW > 0 && viewportH > 0)
                gl.Viewport(0, 0, (uint)viewportW, (uint)viewportH);
            gl.Disable(EnableCap.ScissorTest);
            bool hasViewport = viewportW > 0 && viewportH > 0;
            // sceneDepth: depth-test in the shader (hardware test off). softDepth: soft fade only, hardware test kept.
            bool useSceneDepth = sceneDepth != null && !overlayPass && hasViewport;
            var depthTex = useSceneDepth ? sceneDepth : (!overlayPass && hasViewport ? softDepth : null);
            if (overlayPass || useSceneDepth)
                gl.Disable(EnableCap.DepthTest);
            else
                gl.Enable(EnableCap.DepthTest);
            gl.Disable(EnableCap.CullFace);

            particleShader.Use();
            particleShader.SetTexture("uSceneDepth", 1);
            if (depthTex != null)
            {
                depthTex.Bind(TextureUnit.Texture1);
                particleShader.SetVector2("uSceneDepthSize", viewportW, viewportH);
            }
            particleShader.SetInt("uHasSceneDepth", depthTex != null ? 1 : 0);
            particleShader.SetInt("uUseSceneDepth", useSceneDepth ? 1 : 0);
            // Lit particles take every clustered light when the view built clusters this frame.
            var clusters = ClusteredLightSystem.Active;
            bool clusteredParticles = clusters is { Ready: true } && hasViewport
                && ProjectQualitySettings.Current.ClusteredLighting;
            particleShader.SetInt("uClusteredLights", clusteredParticles ? 1 : 0);
            if (clusteredParticles)
                clusters!.Bind(particleShader, ForwardClusterUnit, viewportW, viewportH);

            var batcher = cache.GetParticleBatcher();

            var globals = GlobalUniforms.ForContext(gl);
            var camPos = SN.Matrix4x4.Invert(view, out var invV) ? invV.Translation : SN.Vector3.Zero;
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time, viewportW, viewportH);

            // Gather emitters, then draw farthest emitter first so blended emitters layer correctly.
            var emitters = s_particleEmitters ??= new List<(ParticleEmitter Pe, float Dist2)>(32);
            emitters.Clear();
            foreach (var root in SceneService.Root)
                GatherParticleEmitters(root, camPos, emitters);
            if (emitters.Count > 1)
                emitters.Sort(static (a, b) => b.Dist2.CompareTo(a.Dist2));
            try
            {
                for (int i = 0; i < emitters.Count; i++)
                {
                    var pe = emitters[i].Pe;
                    if (resolution != ParticleResolutionFilter.All
                        && pe.HalfResolution != (resolution == ParticleResolutionFilter.HalfResolution))
                        continue;
                    DrawParticleEmitter(gl, particleShader, cache, batcher, pe, camPos, overlayPass, weatherOnly, skipWeather,
                        depthTex != null, accumulate);
                }
            }
            finally { emitters.Clear(); }

            if (clusteredParticles)
            {
                particleShader.Use();
                particleShader.SetInt("uClusteredLights", 0);
            }
            if (depthTex != null)
            {
                particleShader.Use();
                particleShader.SetInt("uHasSceneDepth", 0);
                particleShader.SetInt("uUseSceneDepth", 0);
                gl.ActiveTexture(TextureUnit.Texture1);
                gl.BindTexture(TextureTarget.Texture2D, 0);
                gl.ActiveTexture(TextureUnit.Texture0);
            }
            if (overlayPass || useSceneDepth)
                gl.Enable(EnableCap.DepthTest);
            gl.Enable(EnableCap.CullFace);
        }

        /// <summary>
        /// Game View / Player: restore full viewport, depth-test world emitters against the
        /// scene depth texture in the shader, then overlay weather precipitation without depth.
        /// </summary>
        public static void RenderPlayViewParticles(
            GL gl,
            ShaderProgram particleShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            int fb,
            int viewportW,
            int viewportH,
            GPUFramebuffer? sceneDepthFbo)
        {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
            gl.Viewport(0, 0, (uint)viewportW, (uint)viewportH);
            var sceneDepth = sceneDepthFbo?.DepthTexture;
            if (sceneDepth == null)
                gl.Enable(EnableCap.DepthTest);
            RenderParticles(gl, particleShader, cache, in view, in proj, viewportW, viewportH,
                overlayPass: false, skipWeather: true, sceneDepth: sceneDepth);
            RenderParticles(gl, particleShader, cache, in view, in proj, viewportW, viewportH,
                overlayPass: true, weatherOnly: true);
        }

        private static bool TryBindParticleTexture(ParticleEmitter pe, GameObject go, ResourceCache cache)
        {
            var explicitTex = pe.ResolveTexture();
            if (explicitTex != null)
            {
                cache.GetColorTexture(explicitTex).Bind(TextureUnit.Texture0);
                return true;
            }
            for (int bi = 0; bi < go.Behaviors.Count; bi++)
            {
                if (go.Behaviors[bi] is MeshRenderer mr && mr.Material?.Textures != null)
                {
                    var textures = mr.Material.Textures;
                    for (int i = 0; i < textures.Count; i++)
                    {
                        var slot = textures[i];
                        if (slot is RuntimeTexSlot rts && rts.Texture != null)
                        {
                            var usage = rts.Usage?.ToLowerInvariant() ?? "";
                            if (usage.Contains("albedo") || usage == "" || usage.Contains("base") || usage.Contains("diff"))
                            {
                                cache.GetColorTexture(rts.Texture).Bind(TextureUnit.Texture0);
                                return true;
                            }
                        }
                        else if (slot is MaterialTexture mtex && mtex.Texture != null && mtex.Usage == MaterialTexture.TexUsage.Albedo)
                        {
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture0);
                            return true;
                        }
                    }
                    break;
                }
            }
            cache.GetWhiteTexture().Bind(TextureUnit.Texture0);
            return false;
        }

        [ThreadStatic] static List<(ParticleEmitter Pe, float Dist2)>? s_particleEmitters;

        private static void GatherParticleEmitters(GameObject go, SN.Vector3 camPos, List<(ParticleEmitter Pe, float Dist2)> into)
        {
            if (!go.Enabled) return;

            if (SkipPlanetVegetationDraws && IsPlanetVegetationDrawName(go.Name))
                return;

            foreach (var b in go.Behaviors.Each())
            {
                if (b is ParticleEmitter pe && pe.IsActiveAndEnabled && pe.ActiveParticleCount > 0)
                {
                    var w = SceneGraphUtil.AccumulateWorld(go);
                    into.Add((pe, SN.Vector3.DistanceSquared(new SN.Vector3(w.M41, w.M42, w.M43), camPos)));
                }
            }

            foreach (var c in go.Children.Each())
                GatherParticleEmitters(c, camPos, into);
        }

        /// <summary>Whether any live world (non-weather) emitter wants soft particles or half-resolution drawing.</summary>
        public static void ScanParticleFeatures(out bool anySoft, out bool anyHalfRes)
        {
            anySoft = false;
            anyHalfRes = false;
            foreach (var root in SceneService.Root)
                ScanParticleFeatures(root, ref anySoft, ref anyHalfRes);
        }

        static void ScanParticleFeatures(GameObject go, ref bool anySoft, ref bool anyHalfRes)
        {
            if (!go.Enabled || (anySoft && anyHalfRes)) return;
            if (SkipPlanetVegetationDraws && IsPlanetVegetationDrawName(go.Name))
                return;
            foreach (var b in go.Behaviors.Each())
            {
                if (b is ParticleEmitter pe && pe.IsActiveAndEnabled && pe.ActiveParticleCount > 0 && !pe.IsWeatherEmitter)
                {
                    anySoft |= pe.EffectiveSoftParticles;
                    anyHalfRes |= pe.HalfResolution;
                }
            }
            foreach (var c in go.Children.Each())
                ScanParticleFeatures(c, ref anySoft, ref anyHalfRes);
        }

        private static void DrawParticleEmitter(
            GL gl, ShaderProgram shader, ResourceCache cache, GPUParticleBatcher batcher,
            ParticleEmitter pe, SN.Vector3 camPos, bool overlayPass, bool weatherOnly, bool skipWeather,
            bool hasDepthTexture = false, bool accumulate = false)
        {
            var go = pe.gameObject;
            if (go == null) return;
            bool weatherPrecip = pe.IsWeatherEmitter;
            if (weatherOnly && !weatherPrecip) return;
            if (skipWeather && weatherPrecip) return;
            if (weatherPrecip && (UnderwaterQuery.AnyPlayerPlanetSubmerged() || UnderwaterQuery.GetState(camPos).HasValue))
                return;

            var blend = pe.EffectiveBlendMode;
            int activeCount = pe.ActiveParticleCount;
            float[] staging = batcher.EnsureStagingCapacity(activeCount);
            bool sort = pe.SortByDistance && blend != ParticleBlendMode.Additive;
            int count = pe.FillInstancedData(staging, activeCount, sort ? camPos : null);
            if (count <= 0) return;

            shader.Use();
            int particleLook = pe.Look == ParticleLook.Flame ? 2
                : pe.Look == ParticleLook.Streak || pe.StretchAlongVelocity ? 1
                : 0;
            shader.SetInt("uParticleLook", particleLook);
            shader.SetInt("uAlignVelocity", particleLook == 1 ? 1 : 0);
            shader.SetFloat("uStretchLength", Math.Max(0.08f, pe.StretchLength));
            var fall = particleLook == 2 && pe.EmissionDirection.LengthSquared() > 1e-6f
                ? pe.EmissionDirection
                : pe.GetRenderFallDirection();
            shader.SetVector3("uFallDir", fall);
            shader.SetInt("uPremultiplied", blend == ParticleBlendMode.Premultiplied ? 1 : 0);
            shader.SetInt("uLit", pe.Lit ? 1 : 0);
            if (pe.Lit)
                EnvironmentLighting.BindAmbient(gl, shader, SceneGraphUtil.AccumulateWorld(go).Translation);
            shader.SetInt("uFlipbookBlend", pe.EffectiveFlipbookBlending ? 1 : 0);
            shader.SetFloat("uSoftFadeDistance",
                hasDepthTexture && !weatherPrecip && pe.EffectiveSoftParticles ? Math.Max(0.01f, pe.SoftParticleDistance) : 0f);

            bool hasTex = TryBindParticleTexture(pe, go, cache);
            shader.SetTexture("uParticleTex", 0);
            shader.SetInt("uHasTexture", hasTex ? 1 : 0);

            gl.Enable(EnableCap.Blend);
            if (accumulate)
            {
                // Half-resolution buffer: rgb = premultiplied radiance, a = scene transmittance (cleared to 1).
                switch (blend)
                {
                    case ParticleBlendMode.Additive:
                        gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.One, BlendingFactor.Zero, BlendingFactor.One);
                        break;
                    case ParticleBlendMode.Premultiplied:
                        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.Zero, BlendingFactor.OneMinusSrcAlpha);
                        break;
                    default:
                        gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.Zero, BlendingFactor.OneMinusSrcAlpha);
                        break;
                }
            }
            else
            {
                switch (blend)
                {
                    case ParticleBlendMode.Additive:
                        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One);
                        break;
                    case ParticleBlendMode.Premultiplied:
                        gl.BlendFunc(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                        break;
                    default:
                        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                        break;
                }
            }
            gl.DepthMask(false);
            if (weatherPrecip || overlayPass)
                gl.Disable(EnableCap.DepthTest);

            batcher.UploadAndDraw(count);

            if (weatherPrecip || overlayPass)
                gl.Enable(EnableCap.DepthTest);
            gl.DepthMask(true);
            gl.Disable(EnableCap.Blend);
        }

        static bool IsPlanetVegetationDrawName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.StartsWith("BiomeWeatherPrecipitation", StringComparison.Ordinal)
                || name.StartsWith("BiomeGrass", StringComparison.Ordinal)
                || name.StartsWith("BiomeTree", StringComparison.Ordinal)
                || name.StartsWith("AssetGrass", StringComparison.Ordinal)
                || name.StartsWith("AssetTree", StringComparison.Ordinal)
                || name.StartsWith("LocalTree_", StringComparison.Ordinal)
                || name.StartsWith("planet_grass_", StringComparison.Ordinal)
                || name == PlanetVegetationSystem.RuntimeRootName;
        }

        /// <summary>Release thread-local renderer objects before a GL context is destroyed.</summary>
        public static void DisposeStaticGlResources(GL gl)
        {
            // Particle billboard VAO/VBOs are now owned per-context by ResourceCache (GPUParticleBatcher)
            // and disposed via ResourceCache.Dispose() / ResourceCache.FlushAll().
        }

        // ---------- Water rendering ----------

        /// <summary>
        /// Render all water components using the water shader.
        /// Call after opaque pass, before or during transparent pass.
        /// </summary>
        public static void RenderWater(
            GL gl,
            ShaderProgram waterShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 lightDir,
            float ambient,
            float diffuseK,
            SN.Vector3 camPos,
            SN.Vector3 skyColor,
            GPUTexture? opaqueColor = null,
            GPUTexture? opaqueDepth = null,
            SN.Vector3? sunColor = null)
        {
            var globals = GlobalUniforms.ForContext(gl);
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time);
            globals.UpdateLighting(
                lightDir, diffuseK, SN.Vector3.One, ambient,
                lightIsPoint: false, SN.Vector3.Zero, 0f,
                hasShadow: false, SN.Matrix4x4.Identity);

            var scene = new WaterSceneInputs(opaqueColor, opaqueDepth,
                ProjectQualitySettings.ColorToShader(sunColor ?? SN.Vector3.One));
            foreach (var root in SceneService.Root)
                RenderWaterRecursive(gl, waterShader, cache, root, SN.Matrix4x4.Identity, view, proj,
                    lightDir, ambient, diffuseK, camPos, skyColor, in scene);
        }

        readonly record struct WaterSceneInputs(GPUTexture? OpaqueColor, GPUTexture? OpaqueDepth, SN.Vector3 SunColor);

        const int WaterOpaqueColorUnit = 2, WaterOpaqueDepthUnit = 3, WaterEnvUnit = 4, WaterEnvUnit2 = 5;

        /// <summary>Physically based water uniforms, opaque scene copy and reflection probes.</summary>
        static void BindWaterPhysical(GL gl, ShaderProgram shader, ResourceCache cache, Water water,
            SN.Vector3 worldPos, in WaterSceneInputs scene)
        {
            // Dedicated units: ANGLE rejects draws where a samplerCube and a sampler2D share a unit.
            shader.SetTexture("uOpaqueColor", WaterOpaqueColorUnit);
            shader.SetTexture("uOpaqueDepth", WaterOpaqueDepthUnit);
            bool pbr = water.EffectivePhysicallyBased;
            shader.SetInt("uWaterPbr", pbr ? 1 : 0);
            bool wantsScene = pbr && (water.Refraction || water.ScreenSpaceReflections);
            bool hasOpaque = wantsScene && scene.OpaqueColor != null && scene.OpaqueDepth != null;
            if (hasOpaque)
            {
                scene.OpaqueColor!.Bind(TextureUnit.Texture0 + WaterOpaqueColorUnit);
                scene.OpaqueDepth!.Bind(TextureUnit.Texture0 + WaterOpaqueDepthUnit);
                shader.SetVector2("uOpaqueInvSize", 1f / Math.Max(1, scene.OpaqueColor.Width), 1f / Math.Max(1, scene.OpaqueColor.Height));
            }
            else
            {
                var white = cache.GetWhiteTexture();
                white.Bind(TextureUnit.Texture0 + WaterOpaqueColorUnit);
                white.Bind(TextureUnit.Texture0 + WaterOpaqueDepthUnit);
            }
            shader.SetInt("uHasOpaque", hasOpaque ? 1 : 0);
            shader.SetInt("uRefract", water.Refraction ? 1 : 0);

            if (!pbr)
            {
                shader.SetTexture("uEnvMap", WaterEnvUnit);
                shader.SetTexture("uEnvMap2", WaterEnvUnit2);
                shader.SetInt("uHasEnvMap", 0);
                shader.SetInt("uHasEnvMap2", 0);
                return;
            }

            shader.SetInt("uSsr", water.ScreenSpaceReflections ? 1 : 0);
            shader.SetVector3("uSunColor", scene.SunColor);
            shader.SetFloat("uDetailStrength", Math.Max(0f, water.NormalStrength));
            shader.SetFloat("uDetailTiling", Math.Max(0.01f, water.NormalTiling));
            shader.SetFloat("uDetailScroll", water.NormalScrollSpeed);
            shader.SetFloat("uRoughness", Math.Clamp(water.Roughness, 0.02f, 1f));
            var abs = water.Absorption ?? new Vector3(0.45, 0.09, 0.06);
            shader.SetVector3("uAbsorption", new SN.Vector3(
                (float)Math.Max(0.0, abs.X), (float)Math.Max(0.0, abs.Y), (float)Math.Max(0.0, abs.Z)));
            shader.SetFloat("uShoreFade", Math.Max(0f, water.ShoreFadeDistance));
            shader.SetFloat("uRefractionStrength", water.RefractionStrength);
            BindEnvMapToShader(gl, shader, worldPos, WaterEnvUnit, secondUnit: WaterEnvUnit2);
            EnvironmentLighting.BindAmbient(gl, shader, worldPos);
        }

        /// <summary>
        /// True when an enabled physically based <see cref="Water"/> that reads the opaque scene
        /// (refraction or SSR) may be on screen for <paramref name="viewProj"/>.
        /// </summary>
        public static bool AnyVisibleWaterNeedsSceneCopy(in SN.Matrix4x4 viewProj)
        {
            var waters = Water.ActiveWaters;
            for (int i = 0; i < waters.Count; i++)
            {
                var w = waters[i];
                if (w == null || !w.IsActiveAndEnabled || w.gameObject == null) continue;
                if (!w.EffectivePhysicallyBased || !(w.Refraction || w.ScreenSpaceReflections)) continue;
                var world = SceneGraphUtil.AccumulateWorld(w.gameObject);
                float hx = w.Width * 0.5f, hz = w.Length * 0.5f;
                float hy = MathF.Abs(w.WaveAmplitude) + MathF.Abs(w.Wave2Amplitude) + 0.5f;
                if (BoxMayBeVisible(world * viewProj, new SN.Vector3(-hx, -hy, -hz), new SN.Vector3(hx, hy, hz)))
                    return true;
            }
            return false;
        }

        /// <summary>Conservative clip-space test: false only when all 8 corners lie outside one frustum plane.</summary>
        static bool BoxMayBeVisible(in SN.Matrix4x4 localToClip, SN.Vector3 min, SN.Vector3 max)
        {
            int outL = 0, outR = 0, outB = 0, outT = 0, outN = 0, outF = 0;
            for (int c = 0; c < 8; c++)
            {
                var p = new SN.Vector3((c & 1) != 0 ? max.X : min.X, (c & 2) != 0 ? max.Y : min.Y, (c & 4) != 0 ? max.Z : min.Z);
                var clip = SN.Vector4.Transform(new SN.Vector4(p, 1f), localToClip);
                if (clip.X < -clip.W) outL++;
                if (clip.X > clip.W) outR++;
                if (clip.Y < -clip.W) outB++;
                if (clip.Y > clip.W) outT++;
                if (clip.Z < -clip.W) outN++;
                if (clip.Z > clip.W) outF++;
            }
            return outL < 8 && outR < 8 && outB < 8 && outT < 8 && outN < 8 && outF < 8;
        }

        private static void RenderWaterRecursive(
            GL gl, ShaderProgram shader, ResourceCache cache,
            GameObject go, in SN.Matrix4x4 parentWorld,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj,
            SN.Vector3 lightDir, float ambient, float diffuseK,
            SN.Vector3 camPos, SN.Vector3 skyColor, in WaterSceneInputs scene)
        {
            if (!go.Enabled) return;

            var world = TransformUtil.WorldFromTransform(go.Transform) * parentWorld;

            foreach (var b in go.Behaviors.Each())
            {
                if (b is Water water && water.IsActiveAndEnabled)
                {
                    // Ensure the water mesh is built (editor doesn't call Awake)
                    water.EnsureMesh();

                    var mf = go.Behaviors.OfType<MeshFilter>().FirstOrDefault();
                    if (mf?.Mesh == null) continue;

                    shader.Use();
                    shader.SetMatrix4("uModel", world);

                    SN.Matrix4x4.Invert(world, out var invWorld);
                    shader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invWorld));

                    // Wave uniforms
                    shader.SetFloat("uTime", water.AnimTime);
                    shader.SetFloat("uWaveAmp1", water.WaveAmplitude);
                    shader.SetFloat("uWaveFreq1", water.WaveFrequency);
                    shader.SetVector2("uWaveDir1", water.WaveDirection.X, water.WaveDirection.Y);
                    shader.SetFloat("uWaveSteep1", water.WaveSteepness);
                    shader.SetFloat("uWaveAmp2", water.Wave2Amplitude);
                    shader.SetFloat("uWaveFreq2", water.Wave2Frequency);
                    shader.SetVector2("uWaveDir2", water.Wave2Direction.X, water.Wave2Direction.Y);

                    // Water appearance
                    var shallow = ProjectQualitySettings.ColorToShader(new SN.Vector3(water.ShallowColor.X, water.ShallowColor.Y, water.ShallowColor.Z));
                    var deep = ProjectQualitySettings.ColorToShader(new SN.Vector3(water.DeepColor.X, water.DeepColor.Y, water.DeepColor.Z));
                    shader.SetVector4("uShallowColor", shallow.X, shallow.Y, shallow.Z, water.ShallowColor.W);
                    shader.SetVector4("uDeepColor", deep.X, deep.Y, deep.Z, water.DeepColor.W);
                    shader.SetFloat("uFresnelPower", water.FresnelPower);
                    shader.SetFloat("uReflectivity", water.Reflectivity);
                    shader.SetFloat("uTransparency", water.Transparency);
                    shader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);

                    // Foam
                    shader.SetInt("uFoamEnabled", water.FoamEnabled ? 1 : 0);
                    shader.SetFloat("uFoamThreshold", water.FoamDepthThreshold);
                    shader.SetFloat("uFoamIntensity", water.FoamIntensity);
                    shader.SetVector3("uFoamColor", ProjectQualitySettings.ColorToShader(new SN.Vector3(water.FoamColor.X, water.FoamColor.Y, water.FoamColor.Z)));

                    // Sky reflection color (lighting + camera come from FrameGlobals/LightingGlobals UBOs)
                    shader.SetVector3("uSkyColor", ProjectQualitySettings.ColorToShader(skyColor));
                    BindWaterPhysical(gl, shader, cache, water, world.Translation, in scene);

                    // Draw
                    gl.Enable(EnableCap.Blend);
                    gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                    gl.Disable(EnableCap.CullFace);

                    var gpuMesh = cache.GetMesh(mf.Mesh);
                    gpuMesh.Draw();

                    gl.Enable(EnableCap.CullFace);
                    gl.Disable(EnableCap.Blend);
                }
            }

            foreach (var child in go.Children.Each())
                RenderWaterRecursive(gl, shader, cache, child, world, view, proj,
                    lightDir, ambient, diffuseK, camPos, skyColor, in scene);
        }

        // ---------- Post-Processing ----------

        /// <summary>
        /// Apply post-processing effects to the scene texture.
        /// <summary>
        /// Renders a fullscreen quad with the post-processing shader (blended <see cref="PostProcessSettings"/> + real scene depth).
        /// </summary>
        public static void ApplyPostProcessing(
            GL gl,
            ShaderProgram postShader,
            GPUTexture sceneTexture,
            int viewportWidth,
            int viewportHeight,
            PostProcessSettings? settings = null,
            UnderwaterState? underwater = null,
            float underwaterTime = 0f,
            GPUTexture? depthTexture = null,
            bool hdrInput = false,
            GPUTexture? bloomTexture = null,
            int bloomLevels = 0,
            GPUTexture? exposureTexture = null,
            CameraPostInputs camera = default)
        {
            // Always bind the post-process shader, even for passthrough —
            // rendering without a shader causes a black screen.
            postShader.Use();
            postShader.SetTexture("uBloomTex", 2);
            postShader.SetTexture("uExposureTex", 3);
            gl.GetInteger(GetPName.DrawFramebufferBinding, out int presentFb);
            GPUFramebuffer.DrawColorTo(gl, (uint)presentFb);
            gl.ColorMask(true, true, true, true);

            sceneTexture.Bind(TextureUnit.Texture0);
            postShader.SetTexture("uScene", 0);
            postShader.SetVector2("uTexelSize", 1f / viewportWidth, 1f / viewportHeight);

            if (depthTexture != null)
            {
                depthTexture.Bind(TextureUnit.Texture1);
                postShader.SetTexture("uDepthTex", 1);
                postShader.SetInt("uHasDepthTex", 1);
            }
            else
            {
                postShader.SetInt("uHasDepthTex", 0);
            }

            bool toneMapCompare = DebugViewMode == RenderDebugMode.ToneMapCompare;
            postShader.SetInt("uToneMapCompare", toneMapCompare ? 1 : 0);
            bool linear = ProjectQualitySettings.LinearActive;
            postShader.SetInt("uEncodeSrgb", linear && !IsDiagnosticDebugView ? 1 : 0);

            bool needDefaultHdrToneMap = (hdrInput || toneMapCompare) && !IsDiagnosticDebugView;

            if (settings == null)
            {
                // Pass-through for LDR, or single-pass ACES tone map for linear HDR SceneFbo
                postShader.SetInt("uBloomEnabled", 0);
                postShader.SetInt("uFogEnabled", 0);
                postShader.SetInt("uFogHeightBased", 0);
                postShader.SetFloat("uFogHeightFalloff", 0.1f);
                postShader.SetInt("uColorGradingEnabled", needDefaultHdrToneMap ? 1 : 0);
                postShader.SetInt("uVignetteEnabled", 0);
                postShader.SetFloat("uExposure", 1f);
                postShader.SetFloat("uContrast", 1f);
                postShader.SetFloat("uSaturation", 1f);
                postShader.SetFloat("uBrightness", 0f);
                postShader.SetInt("uToneMap", needDefaultHdrToneMap ? (int)ToneMapping.ACES : 0);
                postShader.SetFloat("uBloomThreshold", 1f);
                postShader.SetFloat("uBloomIntensity", 0f);
                postShader.SetInt("uBloomMode", 0);
                postShader.SetInt("uAutoExposure", 0);
                postShader.SetInt("uLGGEnabled", 0);
                postShader.SetVector3("uColorFilterAdj", SN.Vector3.Zero);
            }
            else
            {
                // Bloom: if the scene FBO fell back to LDR (RGBA8), forward shaders already ran
                // in-shader Reinhard c/(c+1), so map the linear threshold through the same curve
                // so bright highlights still trigger bloom instead of getting clipped to zero.
                postShader.SetInt("uBloomEnabled", settings.BloomEnabled ? 1 : 0);
                float effectiveBloomThresh = hdrInput
                    ? settings.BloomThreshold
                    : settings.BloomThreshold / (MathF.Max(settings.BloomThreshold, 0f) + 1f);
                postShader.SetFloat("uBloomThreshold", effectiveBloomThresh);
                postShader.SetFloat("uBloomIntensity", settings.BloomIntensity);
                if (settings.BloomEnabled && bloomTexture != null && bloomLevels > 0)
                {
                    bloomTexture.Bind(TextureUnit.Texture2);
                    postShader.SetInt("uBloomMode", 1);
                    // Each up-sample pass adds one level additively; normalize so intensity matches the legacy look.
                    postShader.SetFloat("uBloomIntensity", settings.BloomIntensity / bloomLevels);
                }
                else
                {
                    postShader.SetInt("uBloomMode", 0);
                }

                if (exposureTexture != null && settings.AutoExposureEnabled)
                {
                    exposureTexture.Bind(TextureUnit.Texture3);
                    postShader.SetInt("uAutoExposure", 1);
                }
                else
                {
                    postShader.SetInt("uAutoExposure", 0);
                }

                bool lgg = settings.ColorGradingEnabled
                    && (settings.Lift != SN.Vector3.Zero || settings.Gamma != SN.Vector3.One || settings.Gain != SN.Vector3.One);
                postShader.SetInt("uLGGEnabled", lgg ? 1 : 0);
                postShader.SetVector3("uLift", settings.Lift);
                postShader.SetVector3("uGammaAdj", settings.Gamma - SN.Vector3.One);
                postShader.SetVector3("uGainAdj", settings.Gain - SN.Vector3.One);
                postShader.SetVector3("uColorFilterAdj", settings.ColorGradingEnabled ? settings.ColorFilter - SN.Vector3.One : SN.Vector3.Zero);

                // Fog (real depth & height fog)
                postShader.SetInt("uFogEnabled", settings.FogEnabled ? 1 : 0);
                postShader.SetVector3("uFogColor", ProjectQualitySettings.ColorToShader(settings.FogColor, linear));
                postShader.SetFloat("uFogDensity", settings.FogDensity);
                postShader.SetFloat("uFogStart", settings.FogStart);
                postShader.SetFloat("uFogEnd", settings.FogEnd);
                postShader.SetInt("uFogHeightBased", settings.FogHeightBased ? 1 : 0);
                postShader.SetFloat("uFogHeightFalloff", settings.FogHeightFalloff);

                // Color Grading (guarantee single-pass tone mapping when presenting linear HDR;
                // on LDR fallback, forward shaders already applied Reinhard so skip a second tone map)
                if (settings.ColorGradingEnabled)
                {
                    postShader.SetInt("uColorGradingEnabled", 1);
                    postShader.SetFloat("uBrightness", settings.Brightness);
                    postShader.SetFloat("uContrast", settings.Contrast);
                    postShader.SetFloat("uSaturation", settings.Saturation);
                    postShader.SetFloat("uExposure", settings.EffectiveExposure);
                    postShader.SetInt("uToneMap", (hdrInput || toneMapCompare) ? (int)settings.ToneMap : 0);
                }
                else if (needDefaultHdrToneMap)
                {
                    postShader.SetInt("uColorGradingEnabled", 1);
                    postShader.SetFloat("uBrightness", 0f);
                    postShader.SetFloat("uContrast", 1f);
                    postShader.SetFloat("uSaturation", 1f);
                    postShader.SetFloat("uExposure", 1f);
                    postShader.SetInt("uToneMap", (int)ToneMapping.ACES);
                }
                else
                {
                    postShader.SetInt("uColorGradingEnabled", 0);
                    postShader.SetFloat("uBrightness", 0f);
                    postShader.SetFloat("uContrast", 1f);
                    postShader.SetFloat("uSaturation", 1f);
                    postShader.SetFloat("uExposure", 1f);
                    postShader.SetInt("uToneMap", 0);
                }

                // Vignette
                postShader.SetInt("uVignetteEnabled", settings.VignetteEnabled ? 1 : 0);
                postShader.SetFloat("uVignetteIntensity", settings.VignetteIntensity);
                postShader.SetFloat("uVignetteSmoothness", settings.VignetteSmoothness);
            }

            bool lens = settings != null && !IsDiagnosticDebugView;
            postShader.SetFloat("uSharpen", lens && settings!.SharpenEnabled ? Math.Clamp(settings.SharpenAmount, 0f, 1f) : 0f);
            postShader.SetFloat("uChromatic", lens && settings!.ChromaticAberrationEnabled ? Math.Clamp(settings.ChromaticAberrationIntensity, 0f, 1f) : 0f);
            postShader.SetFloat("uGrain", lens && settings!.FilmGrainEnabled ? Math.Clamp(settings.FilmGrainIntensity, 0f, 1f) : 0f);
            postShader.SetFloat("uGrainSeed", underwaterTime - MathF.Floor(underwaterTime));
            postShader.SetFloat("uMotionBlur", lens && camera.HasMotion && settings!.MotionBlurEnabled ? Math.Clamp(settings.MotionBlurIntensity, 0f, 1f) : 0f);
            postShader.SetMatrix4("uClipToPrevClip", camera.HasMotion ? camera.ClipToPreviousClip : SN.Matrix4x4.Identity);
            postShader.SetFloat("uSunShafts", lens && camera.HasSun && settings!.SunShaftsEnabled ? Math.Clamp(settings.SunShaftsIntensity, 0f, 1f) : 0f);
            postShader.SetVector2("uSunUv", camera.SunUv.X, camera.SunUv.Y);
            postShader.SetVector3("uSunShaftColor", camera.SunColor);

            // Tone curve variant, baked grading LUT (Lut grading mode) and output dither.
            ColorGradingLutTexture.SetPostProcessUniforms(gl, postShader, settings, linear, hdrInput,
                allowLut: !toneMapCompare && !IsDiagnosticDebugView, dither: linear && !IsDiagnosticDebugView);

            // Underwater. Land weather fog must not run in this pass — it tints
            // and wobbles like the underwater shader when rain is on.
            if (underwater.HasValue)
            {
                var uw = underwater.Value;
                postShader.SetInt("uFogEnabled", 0);
                postShader.SetInt("uUnderwaterEnabled", 1);
                postShader.SetVector3("uUnderwaterTint", uw.Tint);
                postShader.SetFloat("uUnderwaterFogDensity", MathF.Max(0f, uw.FogDensity));
                postShader.SetFloat("uUnderwaterCausticStr", MathF.Max(0f, uw.CausticStrength));
                postShader.SetFloat("uUnderwaterCausticScale", uw.CausticScale > 0.01f ? uw.CausticScale : 1.0f);
                postShader.SetFloat("uUnderwaterCausticSpeed", uw.CausticSpeed >= 0f ? uw.CausticSpeed : 1.0f);
                postShader.SetFloat("uUnderwaterDistortion", MathF.Max(0f, uw.Distortion));
                postShader.SetFloat("uUnderwaterAbsorption", MathF.Max(0f, uw.Absorption));
                postShader.SetFloat("uUnderwaterGodRays", MathF.Max(0f, uw.GodRays));
                postShader.SetFloat("uUnderwaterParticles", MathF.Max(0f, uw.Particles));
                postShader.SetFloat("uUnderwaterVignette", Math.Clamp(uw.Vignette, 0f, 1f));
                postShader.SetFloat("uUnderwaterChromatic", Math.Clamp(uw.Chromatic, 0f, 1f));
                postShader.SetFloat("uUnderwaterTime", underwaterTime);
                postShader.SetFloat("uUnderwaterDepth", uw.Depth);
            }
            else
            {
                postShader.SetInt("uUnderwaterEnabled", 0);
            }

            // Draw fullscreen triangle (covers entire screen with a single triangle).
            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.Blend);
            gl.Disable(EnableCap.CullFace);
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
            gl.Enable(EnableCap.CullFace);
            gl.Enable(EnableCap.DepthTest);
        }

        /// <summary>Backward-compatible overload accepting a <see cref="PostProcessVolume"/> directly.</summary>
        public static void ApplyPostProcessing(
            GL gl,
            ShaderProgram postShader,
            GPUTexture sceneTexture,
            int viewportWidth,
            int viewportHeight,
            PostProcessVolume? volume,
            UnderwaterState? underwater = null,
            float underwaterTime = 0f,
            GPUTexture? depthTexture = null)
        {
            ApplyPostProcessing(gl, postShader, sceneTexture, viewportWidth, viewportHeight,
                volume != null ? PostProcessSettings.FromVolume(volume) : null,
                underwater, underwaterTime, depthTexture);
        }

        /// <summary>
        /// 2-pass separable Depth-of-Field post-processing pass (horizontal -> vertical).
        /// Uses unit 0 (<c>uSceneColor</c>) and unit 1 (<c>uDepthTex</c>).
        /// </summary>
        public static GPUTexture RenderDepthOfField(
            GL gl,
            ShaderProgram dofShader,
            FullscreenQuad fsQuad,
            GPUTexture sceneColor,
            GPUTexture depthTex,
            GPUFramebuffer tempFbo,
            GPUFramebuffer outFbo,
            int width,
            int height,
            PostProcessSettings settings,
            float nearPlane,
            float farPlane)
        {
            dofShader.Use();
            dofShader.SetFloat("uFocusDistance", MathF.Max(settings.DoFFocusDistance, 0.1f));
            dofShader.SetFloat("uAperture", MathF.Max(settings.DoFAperture, 0.5f));
            dofShader.SetFloat("uFocalLength", MathF.Max(settings.DoFFocalLength, 1f));
            dofShader.SetFloat("uMaxBlurRadius", Math.Clamp(settings.DoFMaxBlurRadius, 1f, 16f));
            dofShader.SetFloat("uNearBlurScale", MathF.Max(settings.DoFNearBlurScale, 0f));
            dofShader.SetFloat("uFarBlurScale", MathF.Max(settings.DoFFarBlurScale, 0f));
            dofShader.SetVector2("uTexelSize", 1f / Math.Max(1, width), 1f / Math.Max(1, height));
            dofShader.SetFloat("uNear", MathF.Max(nearPlane, 0.01f));
            dofShader.SetFloat("uFar", MathF.Max(farPlane, nearPlane + 1f));

            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.Blend);
            gl.Disable(EnableCap.CullFace);
            gl.ColorMask(true, true, true, true);

            // Pass 0: horizontal blur -> tempFbo
            tempFbo.Bind();
            sceneColor.Bind(TextureUnit.Texture0);
            dofShader.SetTexture("uSceneColor", 0);
            depthTex.Bind(TextureUnit.Texture1);
            dofShader.SetTexture("uDepthTex", 1);
            dofShader.SetInt("uPass", 0);
            fsQuad.Draw();

            // Pass 1: vertical blur -> outFbo
            outFbo.Bind();
            tempFbo.ColorTexture!.Bind(TextureUnit.Texture0);
            dofShader.SetTexture("uSceneColor", 0);
            depthTex.Bind(TextureUnit.Texture1);
            dofShader.SetTexture("uDepthTex", 1);
            dofShader.SetInt("uPass", 1);
            fsQuad.Draw();

            gl.Enable(EnableCap.CullFace);
            gl.Enable(EnableCap.DepthTest);
            return outFbo.ColorTexture!;
        }

        // ---------- GPU RENDER ENTRY POINT ----------

        /// <summary>
        /// Render the entire scene using GPU draw calls.
        /// Must be called within an active GL context.
        /// </summary>
        // NOTE: Splatmap textures are now managed per-context via ResourceCache.GetTerrainSplatTextures()
        // to avoid cross-GL-context issues between SceneView and GameView.

        // Static string arrays for terrain shader uniforms (avoid per-draw-call allocation)
        private static readonly string[] s_tilingNames = { "uTiling0", "uTiling1", "uTiling2", "uTiling3", "uTiling4", "uTiling5", "uTiling6", "uTiling7" };
        private static readonly string[] s_roughNames = { "uRough0", "uRough1", "uRough2", "uRough3", "uRough4", "uRough5", "uRough6", "uRough7" };
        private static readonly string[] s_metalNames = { "uMetal0", "uMetal1", "uMetal2", "uMetal3", "uMetal4", "uMetal5", "uMetal6", "uMetal7" };
        private static readonly string[] s_hasNormalNames = { "uHasNormal0", "uHasNormal1", "uHasNormal2", "uHasNormal3", "uHasNormal4", "uHasNormal5", "uHasNormal6", "uHasNormal7" };

        public static void RenderGPU(
            GL gl,
            ShaderProgram standardShader,
            ShaderProgram depthShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 lightDir,
            float diffuseK,
            float ambient,
            bool lightIsPoint,
            SN.Vector3 lightPosW,
            float lightRange,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            SN.Vector3 camPos,
            SN.Vector3 sunShineDir = default,
            ShaderProgram? terrainShader = null,
            bool isES = true,
            SN.Vector3 lightColor = default,
            CascadedShadowMap? cascadedShadow = null,
            Action? drawWorldBeforeTransparency = null)
        {
            AsteroidField.RefreshAll();
            Asteroid.RefreshAll();
            var viewProj = view * proj;
            var planes = s_planes ??= new Plane[6];
            ExtractFrustumPlanes(viewProj, planes);

            // Reuse draw-item lists to avoid GC pressure
            var opaqueItems = s_opaqueItems ??= new List<DrawItem>(256);
            var transparentItems = s_transparentItems ??= new List<DrawItem>(64);
            opaqueItems.Clear();
            transparentItems.Clear();

            bool skipPlanetVegInSceneGraph = PlanetVegetationSystem.AnyUseDedicatedRenderPass;
            var prevSkip = SkipPlanetVegetationDraws;
            SkipPlanetVegetationDraws = skipPlanetVegInSceneGraph || prevSkip;

            bool projectedDecals = DecalRenderer.CanRenderInto(gl);
            s_projectedDecalPass = projectedDecals;
            try
            {
                GatherSceneDrawItems(view, proj, planes, opaqueItems, transparentItems, allowReuse: false);
            }
            finally { s_projectedDecalPass = false; }

            SkipPlanetVegetationDraws = prevSkip;
            CaptureForwardMotion(opaqueItems);

            // --- OPAQUE PASS ---
            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Less);
            gl.DepthMask(true);
            gl.Disable(EnableCap.Blend);

            // Upload FrameGlobals & LightingGlobals UBOs once for this pass
            var globals = GlobalUniforms.ForContext(gl);
            var resolvedLightColor = lightColor == default ? new SN.Vector3(1f, 1f, 1f) : lightColor;
            bool hasShadow = cascadedShadow != null || shadowFBO?.DepthTexture != null;
            var windDir = WindSystem.Direction.LengthSquared() > 1e-6f
                ? SN.Vector3.Normalize(WindSystem.Direction)
                : SN.Vector3.UnitX;

            GameRenderPipeline.ExtractNearFar(in proj, out float nearP, out float farP);
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time, nearPlane: nearP, farPlane: farP);
            globals.UpdateLighting(
                lightDir, diffuseK, resolvedLightColor, ambient,
                lightIsPoint, lightPosW, lightRange,
                hasShadow, in shadowVP,
                cascadeCount: hasShadow ? 1 : 0,
                cascadeSplits: new SN.Vector4(1000f, 1000f, 1000f, 1000f),
                windDir: windDir,
                windTime: WindSystem.Time);
            BindNearestPointLights(globals, camPos, lightIsPoint ? lightPosW : null);
            BeginForwardLights(gl, standardShader, lightIsPoint ? lightPosW : null);

            standardShader.Use();
            standardShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);
            standardShader.SetInt("uDebugViewMode", (int)DebugViewMode);

            if (hasShadow)
            {
                standardShader.SetFloat("uShadowBias", 0.008f);
                standardShader.SetVector3("uSunDir", sunShineDir);
                BindShadowMapsToShader(standardShader, shadowFBO, cascadedShadow, 7);
            }
            BindEnvMapToShader(gl, standardShader, camPos, 12, secondUnit: 14);

            bool desktopWireframe = DebugViewMode == RenderDebugMode.Wireframe && !isES;
            if (desktopWireframe)
                gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Line);
            try
            {

            // Build render context for custom shader support
            var renderCtx = new RenderContext
            {
                View = view,
                Proj = proj,
                CamPos = camPos,
                LightDir = lightDir,
                LightColor = resolvedLightColor,
                DiffuseK = diffuseK,
                Ambient = ambient,
                ShadowVP = shadowVP,
                ShadowFBO = shadowFBO,
                CascadedShadow = cascadedShadow,
                SunShineDir = sunShineDir,
                StandardShader = standardShader,
                Cache = cache,
                Globals = globals,
                IsES = isES,
                ForwardLights = true
            };

            // --- BATCH terrain draw items by Terrain reference ---
            // This avoids rebinding splatmap + layer textures for every single chunk.
            // We first draw all non-terrain opaque items (with automatic static-mesh GPU instancing),
            // then group terrain items by terrain.
            Terrain? boundTerrain = null;

            DrawOpaqueItemsWithAutoInstancing(
                gl, standardShader, cache, opaqueItems, in renderCtx,
                skipTerrainWithLayers: terrainShader != null,
                skipAllTerrain: false,
                isGBufferPass: false);

            // Now draw ALL terrain items, grouped by terrain to minimize state changes
            if (terrainShader != null)
            {
                // Restore scene ambient in case last non-terrain item was foliage
                globals.UpdateAmbientIfChanged(ambient);
                terrainShader.Use();
                terrainShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);
                terrainShader.SetFloat("uParallaxStrength", 0.035f);
                terrainShader.SetFloat("uShadowBias", 0.008f);
                terrainShader.SetVector3("uSunDir", sunShineDir);
                BindShadowMapsToShader(
                    terrainShader,
                    hasShadow ? shadowFBO : null,
                    hasShadow ? cascadedShadow : null,
                    7,
                    cache);
                EnvironmentLighting.BindAmbient(gl, terrainShader, camPos, allowProbes: !s_suppressEnvMap);

                gl.Enable(EnableCap.CullFace);
                gl.CullFace(TriangleFace.Back);

                foreach (var item in opaqueItems)
                {
                    if (item.Terrain == null || item.Terrain.Layers.Count <= 0) continue;

                    if (!ReferenceEquals(item.Terrain, boundTerrain))
                    {
                        boundTerrain = item.Terrain;
                        BindTerrainState(gl, terrainShader, cache, boundTerrain);

                gl.Enable(EnableCap.CullFace);
                    }
                    DrawTerrainChunk(gl, terrainShader, cache, item);
                }
            }

            DrawWorldBeforeTransparency(globals, drawWorldBeforeTransparency);
            if (projectedDecals) DecalRenderer.Active?.Render(cache);
            DrawTransparentItems(gl, transparentItems, in renderCtx);
            }
            finally
            {
                if (desktopWireframe)
                    gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Fill);
                EndForwardLights(standardShader);
            }

            // --- WORLD-SPACE UI CANVASES (rendered as transparent overlays in 3D) ---
            RenderWorldSpaceCanvases(gl, cache, in view, in proj);
        }

        // ── Forward TAA per-object motion ──
        [ThreadStatic] static MotionVectorStore? s_forwardMotionCapture;
        [ThreadStatic] static List<DrawItem>? s_forwardVelocityItems;

        /// <summary>
        /// The next <see cref="RenderGPU"/> records every opaque renderer's transform in <paramref name="store"/> and keeps
        /// the moving and skinned ones for <see cref="RenderForwardVelocity"/> (one-shot).
        /// </summary>
        internal static void BeginForwardMotionCapture(MotionVectorStore store)
        {
            s_forwardMotionCapture = store;
            (s_forwardVelocityItems ??= new List<DrawItem>(32)).Clear();
        }

        internal static void EndForwardMotionCapture() => s_forwardMotionCapture = null;

        internal static void ClearForwardVelocityItems() => s_forwardVelocityItems?.Clear();

        static void CaptureForwardMotion(List<DrawItem> opaqueItems)
        {
            var store = s_forwardMotionCapture;
            if (store == null) return;
            s_forwardMotionCapture = null;
            var list = s_forwardVelocityItems ??= new List<DrawItem>(32);
            bool overlays = ProjectQualitySettings.Current.MotionVectorOverlays;
            for (int i = 0; i < opaqueItems.Count; i++)
            {
                var item = opaqueItems[i];
                if (item.Terrain != null || item.Water != null || item.MF?.Mesh == null) continue;
                bool skinned = item.Skinned != null && item.Skinned.HasValidBoneMatrices;
                bool foliage = overlays && item.Tree != null && item.Tree.IsVegetation;
                object key = (object?)item.Skinned ?? item.MR;
                bool moved = store.Moved(key, in item.World);
                store.PreviousModel(key, in item.World);
                // Wind-swayed foliage keeps a static model matrix; it still needs a velocity redraw.
                if (skinned || moved || foliage) list.Add(item);
            }
        }

        /// <summary>
        /// Forward-path velocity pass: redraws the renderers kept by <see cref="BeginForwardMotionCapture"/> with the
        /// <c>MOTION_VECTORS</c> program into <paramref name="target"/>, depth-tested (LEQUAL, no writes) against the
        /// resolved scene depth. Pixels nothing moved over keep the "unknown" sentinel (TAA reprojects them from depth).
        /// <paramref name="proj"/> must be the jittered projection the world was drawn with.
        /// </summary>
        internal static unsafe bool RenderForwardVelocity(GL gl, ShaderProgram shader, ResourceCache cache,
            ForwardVelocityTarget target, GPUTexture sceneDepth, int width, int height, TemporalState temporal,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, float ambient, bool isES)
        {
            var items = s_forwardVelocityItems;
            if (!target.Bind(sceneDepth, width, height)) return false;
            float* sentinel = stackalloc float[4] { TemporalMath.InvalidVelocity + 1f, 0f, 0f, 1f };
            gl.ClearBuffer(BufferKind.Color, 0, sentinel);
            // Overlay velocity (vegetation, water, clouds) is drawn by the caller even when no mesh moved.

            var globals = GlobalUniforms.ForContext(gl);
            var frame = globals.FrameData;
            var lighting = globals.LightingData;
            temporal.ApplyToGlobals(globals);
            GameRenderPipeline.ExtractNearFar(in proj, out float nearP, out float farP);
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time, nearPlane: nearP, farPlane: farP);

            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Lequal);
            gl.DepthMask(false);
            gl.Disable(EnableCap.Blend);
            // The MOTION_VECTORS program may round depth differently from the forward program.
            gl.Enable(EnableCap.PolygonOffsetFill);
            gl.PolygonOffset(-1f, -2f);
            try
            {
                shader.Use();
                shader.SetInt("uInstanced", 0);
                var ctx = new RenderContext
                {
                    View = view,
                    Proj = proj,
                    CamPos = camPos,
                    Ambient = ambient,
                    StandardShader = shader,
                    Cache = cache,
                    Globals = globals,
                    IsES = isES,
                    ForceStandardShader = true,
                    MotionVectors = true,
                    DrawPass = StandardDrawPass.ForwardVelocity
                };
                StandardMaterialDraw.BeginPass();
                s_passBoundProgram = null;
                if (items != null)
                {
                    for (int i = 0; i < items.Count; i++)
                        DrawMeshItem(gl, shader, cache, items[i], in ctx);
                }
            }
            finally
            {
                gl.Disable(EnableCap.PolygonOffsetFill);
                gl.PolygonOffset(0f, 0f);
                gl.DepthFunc(DepthFunction.Less);
                gl.DepthMask(true);
                globals.RestoreFrame(in frame);
                globals.UpdateLighting(in lighting);
                items?.Clear();
            }
            return true;
        }

        /// <summary>
        /// Writes motion for forward-drawn planet overlays and wind vegetation into the already-bound
        /// velocity target. Colour and sorting of the scene pass are unchanged. Missing overlay shaders
        /// skip that layer; TAA then falls back to depth reprojection for those pixels.
        /// </summary>
        internal static void RenderOverlayVelocity(
            GL gl,
            ResourceCache cache,
            TemporalState temporal,
            ShaderProgram? meshVelocityShader,
            ShaderProgram? grassVelocityShader,
            ShaderProgram? forestVelocityShader,
            ShaderProgram? planetWaterVelocityShader,
            ShaderProgram? waterVelocityShader,
            ShaderProgram? cloudVelocityShader,
            ShaderProgram? atmosphereReactiveShader,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            bool isES)
        {
            var globals = GlobalUniforms.ForContext(gl);
            var frame = globals.FrameData;
            var lighting = globals.LightingData;
            temporal.ApplyToGlobals(globals);
            GameRenderPipeline.ExtractNearFar(in proj, out float nearP, out float farP);
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time, nearPlane: nearP, farPlane: farP);

            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Lequal);
            gl.DepthMask(false);
            gl.Disable(EnableCap.Blend);
            gl.Enable(EnableCap.PolygonOffsetFill);
            gl.PolygonOffset(-1f, -2f);
            try
            {
                if (meshVelocityShader != null)
                    RenderPlanetVegetationVelocity(gl, meshVelocityShader, cache, view, proj, camPos, isES);

                float prevWind = temporal.MotionVectors.PreviousWindTime;
                if (forestVelocityShader != null)
                    RenderPlanetWholePlanetForestVelocity(gl, cache, forestVelocityShader, view, proj, camPos, prevWind);
                if (grassVelocityShader != null)
                    RenderPlanetGpuGrassVelocity(gl, cache, grassVelocityShader, view, proj, camPos, prevWind);

                if (waterVelocityShader != null)
                    RenderSceneWaterVelocity(gl, waterVelocityShader, cache, view, proj, camPos, temporal.MotionVectors);
                if (planetWaterVelocityShader != null)
                    RenderPlanetWaterVelocity(gl, planetWaterVelocityShader, cache, view, proj, camPos, temporal.MotionVectors);
                if (cloudVelocityShader != null)
                    RenderPlanetCloudsVelocity(gl, cloudVelocityShader, cache, view, proj, camPos, temporal.MotionVectors);
                if (atmosphereReactiveShader != null)
                    RenderPlanetAtmosphereReactive(gl, atmosphereReactiveShader, cache, view, proj, camPos);
            }
            finally
            {
                gl.Disable(EnableCap.PolygonOffsetFill);
                gl.PolygonOffset(0f, 0f);
                gl.DepthFunc(DepthFunction.Less);
                gl.DepthMask(true);
                gl.Disable(EnableCap.Blend);
                globals.RestoreFrame(in frame);
                globals.UpdateLighting(in lighting);
            }
        }

        static void RenderPlanetVegetationVelocity(GL gl, ShaderProgram shader, ResourceCache cache,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, bool isES)
        {
            var viewProj = view * proj;
            var planes = s_planes ??= new Plane[6];
            ExtractFrustumPlanes(viewProj, planes);
            var globals = GlobalUniforms.ForContext(gl);
            var ctx = new RenderContext
            {
                View = view,
                Proj = proj,
                CamPos = camPos,
                StandardShader = shader,
                Cache = cache,
                Globals = globals,
                IsES = isES,
                ForceStandardShader = true,
                MotionVectors = true,
                PlanetFoliagePass = true,
                DrawPass = StandardDrawPass.ForwardVelocity
            };
            StandardMaterialDraw.BeginPass();
            s_passBoundProgram = null;

            shader.Use();
            shader.SetInt("uInstanced", 0);

            if (PlanetVegetationSystem.AnyUseDedicatedRenderPass)
            {
                var vegOpaque = s_planetVegOpaque ??= new List<DrawItem>(512);
                var vegTransparent = s_planetVegTransparent ??= new List<DrawItem>(64);
                vegOpaque.Clear();
                vegTransparent.Clear();
                var systems = PlanetVegetationSystem.ActiveSystems;
                bool prevSkip = SkipPlanetVegetationDraws;
                SkipPlanetVegetationDraws = false;
                try
                {
                    for (int s = 0; s < systems.Count; s++)
                    {
                        var sys = systems[s];
                        if (sys == null || !sys.IsActiveAndEnabled || !sys.UseDedicatedRenderPass)
                            continue;
                        var root = sys.RuntimeDrawRoot;
                        if (root == null || sys.TerrainGameObject == null)
                            continue;
                        var planetWorld = SceneGraphUtil.AccumulateWorld(sys.TerrainGameObject);
                        GatherDrawItems(root, planetWorld, view, proj, planes, vegOpaque, vegTransparent);
                    }
                }
                finally
                {
                    SkipPlanetVegetationDraws = prevSkip;
                }

                for (int i = 0; i < vegOpaque.Count; i++)
                    DrawMeshItem(gl, shader, cache, vegOpaque[i], in ctx);
                // Cutout foliage in the transparent list still writes velocity; sorted blend is colour-only.
                for (int i = 0; i < vegTransparent.Count; i++)
                    DrawMeshItem(gl, shader, cache, vegTransparent[i], in ctx);
            }

            var treeSystems = PlanetVegetationSystem.ActiveSystems;
            for (int s = 0; s < treeSystems.Count; s++)
            {
                var sys = treeSystems[s];
                if (sys?.TerrainGameObject == null || !sys.IsActiveAndEnabled)
                    continue;
                sys.EnsurePrebuiltWholePlanetTrees();
                var planetWorld = SceneGraphUtil.AccumulateWorld(sys.TerrainGameObject);
                PlanetGpuTrees.Render(
                    gl, shader, cache, sys, planetWorld, view, proj, camPos,
                    SN.Vector3.UnitY, 1f, 0.2f, false, SN.Vector3.Zero, 0f,
                    null, SN.Matrix4x4.Identity, SN.Vector3.UnitY, SN.Vector3.One, null,
                    false, 0, motionVectors: true,
                    prevWindTime: TemporalMath.GpuTreeWindTime(
                        MotionVectorStore.Active?.PreviousWindTime ?? WindSystem.Time));
            }
        }

        static void RenderPlanetGpuGrassVelocity(GL gl, ResourceCache cache, ShaderProgram shader,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, float prevWind)
        {
            var systems = PlanetVegetationSystem.ActiveSystems;
            for (int s = 0; s < systems.Count; s++)
            {
                var sys = systems[s];
                if (sys?.TerrainGameObject == null || !sys.IsActiveAndEnabled)
                    continue;
                var planetWorld = SceneGraphUtil.AccumulateWorld(sys.TerrainGameObject);
                PlanetGpuGrass.Render(gl, cache, sys, planetWorld, view, proj, camPos, SN.Vector3.UnitY, 0.2f, 1f,
                    velocityShader: shader, prevWindTime: prevWind);
            }
        }

        static void RenderPlanetWholePlanetForestVelocity(GL gl, ResourceCache cache, ShaderProgram shader,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, float prevWind)
        {
            var planets = PlanetTerrain.ActivePlanets;
            if (planets.Count == 0) return;
            var systems = PlanetVegetationSystem.ActiveSystems;
            for (int p = 0; p < planets.Count; p++)
            {
                var terrain = planets[p];
                if (terrain?.gameObject == null || terrain.Config == null || !terrain.IsActiveAndEnabled || !terrain.HasBakedStandSurface)
                    continue;
                float planetWorldRadius = Math.Max(1f, terrain.Config.EffectiveWorldRadius) * Math.Max(0.0001f, terrain.GetWorldRadiusScale());
                float camAltitude = (camPos - terrain.GetWorldCenter()).Length() - planetWorldRadius;
                float minOrbitalAltitude = MathF.Min(450f, planetWorldRadius * 0.45f);
                if (camAltitude < minOrbitalAltitude)
                    continue;

                PlanetVegetationSystem? veg = null;
                for (int s = 0; s < systems.Count; s++)
                {
                    if (ReferenceEquals(systems[s]?.TerrainGameObject, terrain.gameObject))
                    {
                        veg = systems[s];
                        break;
                    }
                }

                var planetWorld = SceneGraphUtil.AccumulateWorld(terrain.gameObject);
                SN.Vector3 nearAnchorLocal = SN.Vector3.Zero;
                float crossInner = 0f, crossOuter = 0f;
                veg?.GetNearForestCrossfade(camPos, out nearAnchorLocal, out crossInner, out crossOuter);
                PlanetWholePlanetForest.Render(
                    gl, cache, terrain, veg, planetWorld, view, proj, camPos,
                    SN.Vector3.UnitY, 0.2f, 1f, SN.Vector3.One,
                    nearAnchorLocal, crossInner, crossOuter, false,
                    velocityShader: shader, prevWindTime: prevWind);
            }
        }

        static void RenderPlanetWaterVelocity(GL gl, ShaderProgram shader, ResourceCache cache,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, MotionVectorStore store)
        {
            globalsUpdate(gl, view, proj, camPos);
            shader.Use();
            shader.SetInt("uAlphaTest", 0);
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.gameObject == null || !planet.IsActiveAndEnabled || !planet.EnableWater || planet.Config == null)
                    continue;
                if (GameRenderPipeline.IsDistantCelestialPlanet(planet, camPos))
                    continue;

                bool camInsideCrust = planet.TrySampleWorldDensity(camPos, out float camDensity) && camDensity <= 0f;
                var waterObj = planet.WaterGO;
                var parentWorld = SceneGraphUtil.AccumulateWorld(planet.gameObject);
                var world = waterObj != null
                    ? TransformUtil.WorldFromTransform(waterObj.Transform) * parentWorld
                    : parentWorld;
                var resolvedPlanetCenter = new SN.Vector3(world.M41, world.M42, world.M43);
                float sx = new SN.Vector3(world.M11, world.M12, world.M13).Length();
                float sy = new SN.Vector3(world.M21, world.M22, world.M23).Length();
                float sz = new SN.Vector3(world.M31, world.M32, world.M33).Length();
                float radiusScale = MathF.Max(0.0001f, (sx + sy + sz) / 3f);
                var atmo = ResolvePlanetAtmosphere(planet, null, SN.Vector3.UnitY, 0.2f);
                float planetRadiusWorld = MathF.Max(1f, atmo.GroundRadius * radiusScale);
                float seaLevelWorld = planet.Config.SeaLevel * radiusScale;
                float camDist = (camPos - resolvedPlanetCenter).Length();
                bool nearSurface = camDist < planetRadiusWorld + (planet.Config?.MaxSurfaceRelief() ?? 0f) + 80f;
                float surfaceAlt = MathF.Max(0f, camDist - seaLevelWorld);
                float farWaveFade = surfaceAlt <= 1200f
                    ? 1f
                    : surfaceAlt >= 3200f
                        ? 0f
                        : 1f - (surfaceAlt - 1200f) / 2000f;
                farWaveFade *= farWaveFade;
                float waveScale = Math.Clamp(planet.WaterWaveScale, 0f, 3f);
                float waveSpeed = Math.Clamp(planet.WaterWaveSpeed, 0f, 3f);
                float waveAmp = (nearSurface ? 0.08f : 0.4f) * waveScale * farWaveFade;
                float waveSteep = (nearSurface ? 0.08f : 0.25f) * farWaveFade;

                shader.SetVector3("uPlanetCenter", resolvedPlanetCenter);
                shader.SetFloat("uTime", planet.WaterAnimTime);
                shader.SetFloat("uPrevTime", store.PreviousScalar(planet, planet.WaterAnimTime));
                shader.SetFloat("uWaveAmp1", waveAmp);
                shader.SetFloat("uWaveFreq1", 0.6f);
                shader.SetFloat("uWaveSteep1", waveSteep);
                shader.SetFloat("uWaveAmp2", waveAmp * 0.45f);
                shader.SetFloat("uWaveFreq2", 1.2f);
                shader.SetFloat("uWaterWaveSpeed", waveSpeed);

                gl.Disable(EnableCap.CullFace);
                var leaves = planet.ChunkManager?.GetRenderableLeaves();
                int chunkWaterDrawn = 0;
                if (leaves != null)
                {
                    shader.SetMatrix4("uModel", parentWorld);
                    SN.Matrix4x4.Invert(parentWorld, out var invParent);
                    shader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invParent));
                    for (int i = 0; i < leaves.Count; i++)
                    {
                        var waterMesh = leaves[i].GeneratedWaterMesh;
                        if (waterMesh == null) continue;
                        cache.GetMesh(waterMesh).Draw();
                        chunkWaterDrawn++;
                    }
                }

                if (!camInsideCrust && !nearSurface && chunkWaterDrawn == 0
                    && camDist > planetRadiusWorld * 1.6f)
                {
                    var mf = waterObj?.Behaviors.OfType<MeshFilter>().FirstOrDefault();
                    if (mf?.Mesh != null)
                    {
                        shader.SetMatrix4("uModel", world);
                        SN.Matrix4x4.Invert(world, out var invOrbit);
                        shader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invOrbit));
                        cache.GetMesh(mf.Mesh).Draw();
                    }
                }
                gl.Enable(EnableCap.CullFace);
            }

            static void globalsUpdate(GL gl, in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos)
                => GlobalUniforms.ForContext(gl).UpdateFrame(in view, in proj, camPos, WindSystem.Time);
        }

        static void RenderSceneWaterVelocity(GL gl, ShaderProgram shader, ResourceCache cache,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, MotionVectorStore store)
        {
            GlobalUniforms.ForContext(gl).UpdateFrame(in view, in proj, camPos, WindSystem.Time);
            shader.Use();
            shader.SetInt("uAlphaTest", 0);
            foreach (var root in SceneService.Root)
                RenderSceneWaterVelocityRecursive(gl, shader, cache, root, SN.Matrix4x4.Identity, store);
        }

        static void RenderSceneWaterVelocityRecursive(GL gl, ShaderProgram shader, ResourceCache cache,
            GameObject go, in SN.Matrix4x4 parentWorld, MotionVectorStore store)
        {
            if (!go.Enabled) return;
            var world = TransformUtil.WorldFromTransform(go.Transform) * parentWorld;
            foreach (var b in go.Behaviors.Each())
            {
                if (b is not Water water || !water.IsActiveAndEnabled) continue;
                water.EnsureMesh();
                var mf = go.Behaviors.OfType<MeshFilter>().FirstOrDefault();
                if (mf?.Mesh == null) continue;
                shader.Use();
                shader.SetMatrix4("uModel", world);
                SN.Matrix4x4.Invert(world, out var invWorld);
                shader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invWorld));
                shader.SetFloat("uTime", water.AnimTime);
                shader.SetFloat("uPrevTime", store.PreviousScalar(water, water.AnimTime));
                shader.SetFloat("uWaveAmp1", water.WaveAmplitude);
                shader.SetFloat("uWaveFreq1", water.WaveFrequency);
                shader.SetVector2("uWaveDir1", water.WaveDirection.X, water.WaveDirection.Y);
                shader.SetFloat("uWaveSteep1", water.WaveSteepness);
                shader.SetFloat("uWaveAmp2", water.Wave2Amplitude);
                shader.SetFloat("uWaveFreq2", water.Wave2Frequency);
                shader.SetVector2("uWaveDir2", water.Wave2Direction.X, water.Wave2Direction.Y);
                gl.Disable(EnableCap.CullFace);
                cache.GetMesh(mf.Mesh).Draw();
                gl.Enable(EnableCap.CullFace);
            }
            foreach (var child in go.Children.Each())
                RenderSceneWaterVelocityRecursive(gl, shader, cache, child, world, store);
        }

        static void RenderPlanetCloudsVelocity(GL gl, ShaderProgram shader, ResourceCache cache,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, MotionVectorStore store)
        {
            if (SkipPlanetAtmosphereClouds) return;
            float timeSec = Time.time;
            float prevTime = store.PreviousCloudTime;
            GlobalUniforms.ForContext(gl).UpdateFrame(in view, in proj, camPos, timeSec);
            s_planetCloudShellMesh ??= Mesh.CreateUvSphere(48, 28, 1.0f);
            var gpuMesh = cache.GetMesh(s_planetCloudShellMesh);

            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || GameRenderPipeline.IsDistantCelestialPlanet(planet, camPos)) continue;
                var atmo = ResolvePlanetAtmosphere(planet, null, SN.Vector3.UnitY, 0.2f);
                if (!atmo.Enabled || !atmo.CloudsEnabled || atmo.CloudDensity <= 0.001f || atmo.CloudCoverage <= 0.001f
                    || planet.gameObject == null || !planet.IsActiveAndEnabled)
                    continue;

                var planetCenter = planet.GetWorldCenter();
                float cloudTopHeight = Math.Max(atmo.CloudBaseHeight + 1.0f, atmo.CloudTopHeight);
                float camDist = (camPos - planetCenter).Length();
                bool cameraInsideShell = XboxRenderingRuntime.CameraInsidePlanetSkyShell(
                    camDist, atmo.GroundRadius, cloudTopHeight);

                shader.Use();
                shader.SetVector3("uPlanetCenter", planetCenter);
                shader.SetFloat("uPlanetRadius", atmo.GroundRadius);
                shader.SetFloat("uCloudBaseHeight", atmo.CloudBaseHeight);
                shader.SetFloat("uCloudTopHeight", cloudTopHeight);
                shader.SetFloat("uCloudCoverage", atmo.CloudCoverage);
                shader.SetFloat("uCloudDensity", atmo.CloudDensity);
                shader.SetFloat("uCloudScale", atmo.CloudScale);
                shader.SetFloat("uCloudSoftness", atmo.CloudSoftness);
                shader.SetFloat("uCloudSpeed", atmo.CloudSpeed);
                shader.SetFloat("uTime", timeSec);
                shader.SetFloat("uPrevTime", prevTime);
                shader.SetMatrix4("uModel", SN.Matrix4x4.CreateTranslation(planetCenter));

                BindPlanetSkyShellRaster(gl, cameraInsideShell);
                gpuMesh.Draw();
            }
            gl.Enable(EnableCap.CullFace);
            gl.CullFace(TriangleFace.Back);
        }

        static void RenderPlanetAtmosphereReactive(GL gl, ShaderProgram shader, ResourceCache cache,
            in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos)
        {
            if (SkipPlanetAtmosphereClouds) return;
            GlobalUniforms.ForContext(gl).UpdateFrame(in view, in proj, camPos, WindSystem.Time);
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.gameObject == null || !planet.IsActiveAndEnabled || planet.Config == null
                    || GameRenderPipeline.IsDistantCelestialPlanet(planet, camPos))
                    continue;
                var atmo = ResolvePlanetAtmosphere(planet, null, SN.Vector3.UnitY, 0.2f);
                if (!atmo.Enabled) continue;

                var shellMf = planet.WaterGO?.Behaviors.OfType<MeshFilter>().FirstOrDefault();
                if (shellMf?.Mesh == null || planet.WaterGO == null) continue;

                var parentWorld = SceneGraphUtil.AccumulateWorld(planet.gameObject);
                var world = TransformUtil.WorldFromTransform(planet.WaterGO.Transform) * parentWorld;
                var planetCenter = planet.GetWorldCenter();

                shader.Use();
                shader.SetMatrix4("uModel", world);
                shader.SetVector3("uPlanetCenter", planetCenter);
                shader.SetFloat("uPlanetRadius", atmo.GroundRadius);
                shader.SetFloat("uAtmosphereHeight", atmo.AtmosphereHeight);

                gl.Disable(EnableCap.CullFace);
                cache.GetMesh(shellMf.Mesh).Draw();

                var atmoComp = planet.Atmosphere;
                if (atmoComp != null && atmoComp.EnableAurora && atmoComp.AuroraIntensity > 0.001f)
                {
                    float groundR = MathF.Max(1f, atmo.GroundRadius);
                    float auroraAlt = MathF.Max(10f, atmoComp.AuroraAltitude);
                    float minClear = MathF.Max(atmo.AtmosphereHeight + 40f, groundR * 0.03f);
                    if (auroraAlt < minClear) auroraAlt = minClear;
                    shader.SetFloat("uPlanetRadius", groundR);
                    shader.SetFloat("uAtmosphereHeight", auroraAlt);
                    cache.GetMesh(shellMf.Mesh).Draw();
                }
                gl.Enable(EnableCap.CullFace);
            }
        }

        static void DrawWorldBeforeTransparency(GlobalUniforms globals, Action? drawWorld)
        {
            if (drawWorld == null) return;
            // Dedicated planet draws update the shared UBOs for their own shaders.
            var frame = globals.FrameData;
            var lighting = globals.LightingData;
            try { drawWorld(); }
            finally
            {
                globals.RestoreFrame(in frame);
                globals.UpdateLighting(in lighting);
            }
        }

        static void DrawTransparentItems(GL gl, List<DrawItem> items, in RenderContext ctx)
        {
            if (items.Count == 0) return;

            StandardMaterialDraw.BeginPass();
            s_passBoundProgram = null;
            // The camera looks along -Z, so farther geometry has a smaller view-space Z.
            items.Sort((a, b) => a.SortZ.CompareTo(b.SortZ));
            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Less);
            gl.DepthMask(false);
            gl.Enable(EnableCap.Blend);
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            try
            {
                var shader = ctx.StandardShader;
                shader.Use();
                shader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);
                shader.SetInt("uDebugViewMode", (int)DebugViewMode);
                if (ctx.CascadedShadow != null || ctx.ShadowFBO?.DepthTexture != null)
                {
                    shader.SetFloat("uShadowBias", 0.008f);
                    shader.SetVector3("uSunDir", ctx.SunShineDir);
                    BindShadowMapsToShader(shader, ctx.ShadowFBO, ctx.CascadedShadow, 7);
                }
                BindEnvMapToShader(gl, shader, ctx.CamPos, 12, secondUnit: 14);
                if (ctx.ForwardLights)
                    LocalShadowAtlas.BindActive(gl, shader, 13);

                foreach (var item in items)
                    DrawMeshItem(gl, shader, ctx.Cache, item, in ctx);
                ctx.StandardShader.Use();
            }
            finally
            {
                gl.DepthMask(true);
                gl.Disable(EnableCap.Blend);
            }
        }

        /// <summary>
        /// Render world-space UI canvases as textured quads in 3D space.
        /// Called at the end of the forward pass after the transparent pass.
        /// </summary>
        public static void RenderWorldSpaceCanvases(
            GL gl,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj)
        {
            var worldCanvases = Component.UI.Canvas.GetWorldSpaceCanvases();

            if (worldCanvases.Count == 0) return;

            // World-space canvases are rendered by the CanvasRenderer instance
            // owned by the view (GameView/SceneView). The view calls
            // CanvasRenderer.RenderWorldCanvas() for each world-space canvas
            // after calling RenderGPU(). This static method is a hook for
            // future use if we want to batch world-space canvases in the scene renderer.
        }

        /// <summary>
        /// Render the scene depth-only for shadow map generation.
        /// </summary>
        public static void RenderShadowPass(
            GL gl,
            ShaderProgram depthShader,
            ResourceCache cache,
            in SN.Matrix4x4 lightVP)
        {
            Profiler.ShadowPassDepth++;
            try
            {
            RenderShadowPassCore(gl, depthShader, cache, in lightVP);
            }
            finally
            {
                Profiler.ShadowPassDepth = Math.Max(0, Profiler.ShadowPassDepth - 1);
            }
        }

        static void RenderShadowPassCore(
            GL gl,
            ShaderProgram depthShader,
            ResourceCache cache,
            in SN.Matrix4x4 lightVP)
        {
            var planes = s_shadowPlanes ??= new Plane[6];
            ExtractFrustumPlanes(lightVP, planes);

            depthShader.Use();

            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Less);
            gl.DepthMask(true);

            foreach (var root in SceneService.Root)
            {
                RenderShadowNode(gl, depthShader, cache, root, SN.Matrix4x4.Identity, lightVP, planes);
            }

            if (PlanetVegetationSystem.AnyUseDedicatedRenderPass)
            {
                var systems = PlanetVegetationSystem.ActiveSystems;
                bool prevSkip = SkipPlanetVegetationDraws;
                SkipPlanetVegetationDraws = false;
                try
                {
                    for (int s = 0; s < systems.Count; s++)
                    {
                        var sys = systems[s];
                        if (sys == null || !sys.IsActiveAndEnabled || !sys.UseDedicatedRenderPass)
                            continue;
                        var root = sys.RuntimeDrawRoot;
                        if (root == null || sys.TerrainGameObject == null)
                            continue;
                        var planetWorld = SceneGraphUtil.AccumulateWorld(sys.TerrainGameObject);
                        RenderShadowNode(gl, depthShader, cache, root, planetWorld, lightVP, planes);
                    }
                }
                finally
                {
                    SkipPlanetVegetationDraws = prevSkip;
                }
            }

            RenderPlanetLeafShadows(gl, depthShader, cache, lightVP, planes);

            // Restore default back-face culling after shadow pass
            gl.Enable(EnableCap.CullFace);
            gl.CullFace(TriangleFace.Back);
        }

        /// <summary>
        /// Draw GPU-cached planet leaves into the existing camera-centered shadow map.
        /// Leaves are not scene nodes, so they would otherwise never occlude cave mouths or crater rims.
        /// </summary>
        private static void RenderPlanetLeafShadows(
            GL gl,
            ShaderProgram depthShader,
            ResourceCache cache,
            in SN.Matrix4x4 lightVP,
            Plane[] planes)
        {
            var planets = PlanetTerrain.ActivePlanets;
            int planetCount = planets.Count;
            if (planetCount == 0 || SkipPlanetLeafShadows) return;

            depthShader.SetInt("uHasBones", 0);
            gl.Enable(EnableCap.CullFace);
            gl.CullFace(TriangleFace.Back);

            for (int p = 0; p < planetCount; p++)
            {
                var planet = planets[p];
                if (planet == null || !planet.IsActiveAndEnabled || planet.gameObject == null)
                    continue;

                var leaves = planet.ChunkManager?.GetRenderableLeaves();
                if (leaves == null || leaves.Count == 0)
                    continue;

                var planetWorld = SceneGraphUtil.AccumulateWorld(planet.gameObject);

                for (int i = 0; i < leaves.Count; i++)
                {
                    var mesh = leaves[i].GeneratedMesh;
                    if (mesh == null) continue;

                    var sph = GetMeshSphere(mesh);
                    if (!SphereInsideFrustum(ref sph, planetWorld, planes)) continue;

                    var gpuMesh = cache.GetMesh(mesh);
                    depthShader.SetMatrix4("uMVP", planetWorld * lightVP);
                    gpuMesh.Draw();
                    // Cave meshes stay out of the sun shadow map. They sit under the
                    // shell and were darkening the surface, then flickering as chunks
                    // streamed in and out.
                }
            }
        }

        /// <summary>
        /// Render cascaded shadow maps. Renders the shadow pass once per cascade.
        /// </summary>
        public static void RenderCascadedShadowPass(
            GL gl,
            ShaderProgram depthShader,
            ResourceCache cache,
            CascadedShadowMap csm,
            uint defaultFB = 0,
            int cascadeMask = 0xF)
        {
            // Linear projects pancake casters behind the cascade's near plane (depth clamp on desktop,
            // vertex clamp on GLES). Gamma keeps the legacy near-plane clipping.
            bool pancake = ProjectQualitySettings.LinearActive;
            bool isES = GlobalUniforms.ForContext(gl).IsES;
            if (pancake)
            {
                if (isES)
                {
                    depthShader.Use();
                    depthShader.SetInt("uShadowPancake", 1);
                }
                else gl.Enable(EnableCap.DepthClamp);
            }
            try
            {
            for (int i = 0; i < csm.CascadeCount; i++)
            {
                if ((cascadeMask & (1 << i)) == 0) continue;
                var cascade = csm.Cascades[i];
                cascade.Begin(gl);
                gl.Viewport(0, 0, (uint)cascade.Width, (uint)cascade.Height);
#if XBOX_UWP
                // Near cascade keeps planet crust contact shadows; far cascade skips the
                // full GetRenderableLeaves redraw (largest Xbox Shadows FrameProfile cost).
                bool prevSkipLeaves = SkipPlanetLeafShadows;
                if (i > 0) SkipPlanetLeafShadows = true;
                try
                {
#endif
                RenderShadowPass(gl, depthShader, cache, csm.LightVPs[i]);
#if XBOX_UWP
                }
                finally
                {
                    SkipPlanetLeafShadows = prevSkipLeaves;
                }
#endif
                cascade.End(gl, defaultFB);
            }
            }
            finally
            {
                if (pancake)
                {
                    if (isES)
                    {
                        depthShader.Use();
                        depthShader.SetInt("uShadowPancake", 0);
                    }
                    else gl.Disable(EnableCap.DepthClamp);
                }
            }
        }

        private static readonly string[] s_cascadeSamplerNames = { "uShadowMap", "uShadowMapC1", "uShadowMapC2", "uShadowMapC3" };

        /// <summary>
        /// Bind cascaded shadow map textures and upload cascade matrices/splits to <c>LightingGlobals</c>.
        /// </summary>
        public static void BindCascadeShadowUniforms(
            ShaderProgram shader,
            CascadedShadowMap csm,
            int baseTextureUnit = 7)
        {
            int count = Math.Clamp(csm.CascadeCount, 1, 4);

            // Bind cascade shadow maps to texture units
            for (int i = 0; i < count; i++)
            {
                int unit = baseTextureUnit + i;
                csm.Cascades[i].FBO.DepthTexture?.Bind(TextureUnit.Texture0 + unit);
                shader.SetTexture(s_cascadeSamplerNames[i], unit);
            }
            // Assign any unused cascade samplers to the last valid cascade unit so none stay on unit 0
            // (prevents sampler2D vs sampler2DArray collisions on unit 0 under OpenGL ES / ANGLE).
            int fallbackUnit = baseTextureUnit + count - 1;
            for (int i = count; i < 4; i++)
                shader.SetTexture(s_cascadeSamplerNames[i], fallbackUnit);

            // Upload per-cascade VP matrices and split distances into LightingGlobals UBO
            var vp0 = csm.LightVPs[0];
            var vp1 = count > 1 ? csm.LightVPs[1] : vp0;
            var vp2 = count > 2 ? csm.LightVPs[2] : vp1;
            var vp3 = count > 3 ? csm.LightVPs[3] : vp2;
            var splits = new SN.Vector4(
                csm.SplitDistances[0],
                count > 1 ? csm.SplitDistances[1] : 1000f,
                count > 2 ? csm.SplitDistances[2] : 1000f,
                count > 3 ? csm.SplitDistances[3] : 1000f);

            GlobalUniforms.ForContext(shader.GL).UpdateCascadedShadows(
                count, in vp0, in vp1, in vp2, in vp3, splits);
        }

        /// <summary>
        /// Bind either all 4 CSM cascades (units 7..10) or a single shadow map (unit 7) to <paramref name="shader"/>.
        /// Always assigns <c>uShadowMap</c> and <c>uShadowMapC1..C3</c> to <paramref name="baseUnit"/>..+3 so no
        /// <c>sampler2D</c> shadow uniform can remain at default unit 0 (which ANGLE rejects if unit 0 holds a <c>sampler2DArray</c>).
        /// </summary>
        internal static void BindShadowMapsToShader(
            ShaderProgram shader,
            GPUFramebuffer? shadowFBO,
            CascadedShadowMap? csm,
            int baseUnit = 7,
            ResourceCache? fallbackCache = null)
        {
            if (csm != null)
            {
                BindCascadeShadowUniforms(shader, csm, baseUnit);
            }
            else if (shadowFBO?.DepthTexture != null)
            {
                shadowFBO.DepthTexture.Bind(TextureUnit.Texture0 + baseUnit);
                shader.SetTexture("uShadowMap", baseUnit);
                shader.SetTexture("uShadowMapC1", baseUnit);
                shader.SetTexture("uShadowMapC2", baseUnit);
                shader.SetTexture("uShadowMapC3", baseUnit);
            }
            else
            {
                ShadowSampling.BindFallback(shader.GL, baseUnit);
                shader.SetTexture("uShadowMap", baseUnit);
                shader.SetTexture("uShadowMapC1", baseUnit);
                shader.SetTexture("uShadowMapC2", baseUnit);
                shader.SetTexture("uShadowMapC3", baseUnit);
            }
        }

        /// <summary>
        /// Bind the nearest captured <see cref="ReflectionProbe"/> cubemap (<c>uEnvMap</c>) to
        /// <paramref name="textureUnit"/>, or disable env-map sampling if none is captured or capture is in progress.
        /// </summary>
        public static void BindEnvMapToShader(
            GL gl,
            ShaderProgram shader,
            SN.Vector3 worldPos,
            int textureUnit,
            GPUTexture? explicitCubemap = null,
            float explicitIntensity = 0f,
            int secondUnit = -1)
        {
            // Always assign uEnvMap to its dedicated texture unit (even when uHasEnvMap == 0).
            // OpenGL / GLES 3.0 (strictly enforced by ANGLE) rejects draw calls with GL_INVALID_OPERATION
            // if a samplerCube (defaulting to unit 0) shares a texture unit with a sampler2D (uAlbedoTex on unit 0).
            shader.SetTexture("uEnvMap", textureUnit);
            shader.SetTexture("uEnvMap2", secondUnit >= 0 ? secondUnit : textureUnit);
            shader.SetInt("uHasEnvMap2", 0);
            shader.SetVector2("uEnvGgx", 0f, 0f);

            if (s_suppressEnvMap)
            {
                shader.SetInt("uHasEnvMap", 0);
                shader.SetFloat("uEnvIntensity", 0f);
                shader.SetFloat("uEnvMaxMip", 0f);
                EnvironmentLighting.BindAmbient(gl, shader, worldPos, allowProbes: false);
                if (shader.GetUniformLocation("uHasLightProbeSample") >= 0)
                    shader.SetInt("uHasLightProbeSample", 0);
                return;
            }

            GPUTexture? cube = explicitCubemap;
            float intensity = explicitIntensity;
            float maxMip = cube != null ? CubeMaxMip(cube) : 0f;
            bool ggx0 = false;
            ReflectionProbe? probe = null, probe2 = null;
            if (cube == null)
            {
                probe = ReflectionProbe.GetBestTwoForPosition(worldPos, gl, out probe2);
                var probeCube = probe?.GetCubemap(gl);
                if (probe != null && probeCube != null && probe.HasCapturedFor(gl) && probe.Intensity > 0.001f)
                {
                    cube = probeCube;
                    intensity = probe.Intensity;
                    var ps = probe.GetState(gl);
                    ggx0 = ps.GgxFiltered;
                    maxMip = ggx0 ? ps.MaxMip : CubeMaxMip(cube);
                }
                else
                {
                    probe = null;
                    if (EnvironmentLighting.TryGetSkyProbe(gl, out var skyCube, out int skyMip, out float skyIntensity))
                    {
                        cube = skyCube;
                        intensity = skyIntensity;
                        maxMip = skyMip;
                        ggx0 = true;
                    }
                }
            }

            EnvironmentLighting.BindAmbient(gl, shader, worldPos);
            LightProbeVolume.BindForwardSample(shader, worldPos);

            if (cube != null && intensity > 0.001f)
            {
                cube.BindCubemap(TextureUnit.Texture0 + textureUnit);
                shader.SetInt("uHasEnvMap", 1);
                shader.SetFloat("uEnvIntensity", Math.Clamp(intensity, 0f, 3f));
                shader.SetFloat("uEnvMaxMip", maxMip);
                bool ggx1 = false;

                Span<SN.Vector4> boxMin = stackalloc SN.Vector4[2];
                Span<SN.Vector4> boxMax = stackalloc SN.Vector4[2];
                Span<SN.Vector4> probePos = stackalloc SN.Vector4[2];
                PackProbeBox(probe, out boxMin[0], out boxMax[0], out probePos[0]);

                var cube2 = probe2?.GetCubemap(gl);
                if (secondUnit >= 0 && probe != null && probe2 != null && cube2 != null && probe2.HasCapturedFor(gl))
                {
                    cube2.BindCubemap(TextureUnit.Texture0 + secondUnit);
                    shader.SetInt("uHasEnvMap2", 1);
                    shader.SetFloat("uEnvIntensity2", Math.Clamp(probe2.Intensity, 0f, 3f));
                    var ps2 = probe2.GetState(gl);
                    ggx1 = ps2.GgxFiltered;
                    shader.SetFloat("uEnvMaxMip2", ggx1 ? ps2.MaxMip : CubeMaxMip(cube2));
                    PackProbeBox(probe2, out boxMin[1], out boxMax[1], out probePos[1]);
                }
                shader.SetVector2("uEnvGgx", ggx0 ? 1f : 0f, ggx1 ? 1f : 0f);
                shader.SetVector4Array("uEnvBoxMin", boxMin);
                shader.SetVector4Array("uEnvBoxMax", boxMax);
                shader.SetVector4Array("uEnvProbePos", probePos);
            }
            else
            {
                shader.SetInt("uHasEnvMap", 0);
                shader.SetFloat("uEnvIntensity", 0f);
                shader.SetFloat("uEnvMaxMip", 0f);
            }
        }

        private static float CubeMaxMip(GPUTexture cube)
            => MathF.Max(0f, MathF.Floor(MathF.Log2(Math.Max(1, cube.Width))));

        /// <summary>Copy level 0 of every face of <paramref name="src"/> into <paramref name="dst"/> through the bound read framebuffer.</summary>
        private static void CopyCubeLevel0(GL gl, GPUTexture src, GPUTexture dst)
        {
            uint size = (uint)Math.Min(src.Width, dst.Width);
            gl.BindTexture(TextureTarget.TextureCubeMap, dst.Handle);
            for (int face = 0; face < 6; face++)
            {
                gl.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0,
                    TextureTarget.TextureCubeMapPositiveX + face, src.Handle, 0);
                gl.CopyTexSubImage2D(TextureTarget.TextureCubeMapPositiveX + face, 0, 0, 0, 0, 0, size, size);
            }
            gl.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.TextureCubeMapPositiveX, 0, 0);
            gl.BindTexture(TextureTarget.TextureCubeMap, 0);
        }

        /// <summary>xyz = box min/max, min.w = box projection flag, max.w = blend distance. Null probe = unbounded, no projection.</summary>
        private static void PackProbeBox(ReflectionProbe? probe, out SN.Vector4 boxMin, out SN.Vector4 boxMax, out SN.Vector4 probePos)
        {
            if (probe == null)
            {
                boxMin = new SN.Vector4(-1e6f, -1e6f, -1e6f, 0f);
                boxMax = new SN.Vector4(1e6f, 1e6f, 1e6f, 1f);
                probePos = SN.Vector4.Zero;
                return;
            }
            probe.GetWorldBox(out var bmin, out var bmax, out var pos);
            boxMin = new SN.Vector4(bmin, probe.BoxProjection ? 1f : 0f);
            boxMax = new SN.Vector4(bmax, MathF.Max(0.001f, probe.BlendDistance));
            probePos = new SN.Vector4(pos, 1f);
        }

        // OpenGL cubemap face directions and exact up vectors (+X, -X, +Y, -Y, +Z, -Z)
        private static readonly SN.Vector3[] s_cubeFaceDirs =
        {
            new SN.Vector3( 1f,  0f,  0f),
            new SN.Vector3(-1f,  0f,  0f),
            new SN.Vector3( 0f,  1f,  0f),
            new SN.Vector3( 0f, -1f,  0f),
            new SN.Vector3( 0f,  0f,  1f),
            new SN.Vector3( 0f,  0f, -1f),
        };

        private static readonly SN.Vector3[] s_cubeFaceUps =
        {
            new SN.Vector3(0f, -1f,  0f),
            new SN.Vector3(0f, -1f,  0f),
            new SN.Vector3(0f,  0f,  1f),
            new SN.Vector3(0f,  0f, -1f),
            new SN.Vector3(0f, -1f,  0f),
            new SN.Vector3(0f, -1f,  0f),
        };

        /// <summary>
        /// Capture up to 1 pending <see cref="ReflectionProbe"/> cubemap per frame (6 faces, 90° FOV,
        /// Sky + forward opaque scene + terrain + planets) with <c>uHasEnvMap = 0</c> to avoid feedback,
        /// then generate mipmaps and cleanly restore previous FBO, viewport, and <c>FrameGlobals</c> UBO.
        /// </summary>
        public static unsafe void CaptureReflectionProbes(
            GL gl,
            ViewRenderResources res,
            SN.Vector3 lightDir,
            float diffuseK,
            float ambient,
            bool lightIsPoint,
            SN.Vector3 lightPosW,
            float lightRange,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            SN.Vector3 sunSD,
            SN.Vector3 lightColor,
            Light? light,
            Avalonia.Media.Color skyTop,
            Avalonia.Media.Color skyBot,
            SN.Vector3? sunDir,
            Texture2D? skyTex,
            float skyMix,
            float skyYaw,
            SN.Vector3 fallbackSun,
            SN.Vector3? planetSkyUp = null)
        {
            if (res.Standard == null || res.Depth == null || res.Sky == null || res.FsQuad == null || res.Cache == null)
                return;

            EnvironmentLighting.UpdateSkyProbe(gl, res, skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);

            var probes = ReflectionProbe.ActiveProbes;
            if (probes.Count == 0) return;

            bool linear = ProjectQualitySettings.LinearActive;
            bool canFilter = EnvironmentLighting.FilterAvailable(gl);
            bool wantSH = canFilter && EnvironmentLighting.AmbientEnabled;
            ReflectionProbe? target = null;
            ReflectionProbe.ProbeGpuState? targetState = null;
            for (int i = 0; i < probes.Count; i++)
            {
                var p = probes[i];
                if (p is not { IsActiveAndEnabled: true, gameObject: not null }) continue;
                var state = p.EnsureGpuResources(gl);
                bool stale = state.HasCaptured &&
                    ((canFilter && p.UsesGgx(linear)) != state.GgxFiltered || (wantSH && !state.HasAmbientSH));
                if (state.NeedsCapture || stale || p.ShouldRefreshRealtime(gl))
                {
                    target = p;
                    targetState = state;
                    break; // Limit to 1 probe capture per frame to avoid hitches
                }
            }

            if (target == null || targetState?.Cubemap == null || target.gameObject == null) return;

            var targetCubemap = targetState.Cubemap;
            int size = Math.Clamp(targetCubemap.Width, 16, 512);

            // Save caller GL state & FrameGlobals UBO
            gl.GetInteger(GetPName.DrawFramebufferBinding, out int prevFb);
            Span<int> prevViewport = stackalloc int[4];
            gl.GetInteger(GetPName.Viewport, prevViewport);

            var globals = GlobalUniforms.ForContext(gl);
            var savedFrame = globals.FrameData;

            // Ensure reusable capture FBO + depth renderbuffer matching probe size
            if (res.ProbeCaptureFbo == 0)
                res.ProbeCaptureFbo = gl.GenFramebuffer();
            if (res.ProbeCaptureDepthRbo == 0)
                res.ProbeCaptureDepthRbo = gl.GenRenderbuffer();

            gl.BindFramebuffer(FramebufferTarget.Framebuffer, res.ProbeCaptureFbo);
            if (res.ProbeCaptureSize != size)
            {
                gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, res.ProbeCaptureDepthRbo);
                gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.DepthComponent24, (uint)size, (uint)size);
                gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
                    RenderbufferTarget.Renderbuffer, res.ProbeCaptureDepthRbo);
                gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
                res.ProbeCaptureSize = size;
            }

            DrawBufferMode color0 = DrawBufferMode.ColorAttachment0;
            gl.DrawBuffers(1, &color0);

            if (targetState.IsHdr)
            {
                gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                    TextureTarget.TextureCubeMapPositiveX, targetCubemap.Handle, 0);
                if (gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
                {
                    targetState = target.FallBackToLdr(gl);
                    targetCubemap = targetState.Cubemap!;
                }
            }

            // GGX: faces go to a scratch cube that is then importance-sampled into the probe's mip chain.
            bool ggx = canFilter && target.UsesGgx(linear);
            var renderCube = ggx ? EnvironmentLighting.GetScratchCube(gl, targetCubemap.Width, targetState.IsHdr) : targetCubemap;

            var worldMat = SceneGraphUtil.AccumulateWorld(target.gameObject);
            var probePos = new SN.Vector3(worldMat.M41, worldMat.M42, worldMat.M43);
            var faceProj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI * 0.5f, 1f, 0.1f, 500f);

            bool prevSuppress = s_suppressEnvMap;
            bool prevHdr = HdrOutputActive;
            var prevDebug = DebugViewMode;
            s_suppressEnvMap = true;
            HdrOutputActive = targetState.IsHdr;
            DebugViewMode = RenderDebugMode.Lit;

            try
            {
                gl.Viewport(0, 0, (uint)size, (uint)size);
                gl.Enable(EnableCap.DepthTest);
                gl.DepthFunc(DepthFunction.Less);
                gl.DepthMask(true);
                gl.Disable(EnableCap.Blend);
                gl.ColorMask(true, true, true, true);

                for (int face = 0; face < 6; face++)
                {
                    gl.FramebufferTexture2D(
                        FramebufferTarget.Framebuffer,
                        FramebufferAttachment.ColorAttachment0,
                        TextureTarget.TextureCubeMapPositiveX + face,
                        renderCube.Handle,
                        0);

                    gl.ClearColor(0.12f, 0.12f, 0.15f, 1f);
                    gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

                    var faceView = SN.Matrix4x4.CreateLookAt(
                        probePos,
                        probePos + s_cubeFaceDirs[face],
                        s_cubeFaceUps[face]);

                    globals.UpdateFrame(in faceView, in faceProj, probePos, WindSystem.Time, size, size, 0.1f, 500f);

                    // 1. Skybox
                    Sky.RenderGPU(gl, res.Sky, res.FsQuad, res.Cache, faceView, faceProj,
                        skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);

                    // 2. Opaque scene + terrain (forward pass, env map suppressed)
                    RenderGPU(gl, res.Standard, res.Depth, res.Cache,
                        faceView, faceProj, lightDir, diffuseK, ambient,
                        lightIsPoint, lightPosW, lightRange,
                        shadowFBO, shadowVP, probePos, sunSD,
                        terrainShader: res.Terrain, isES: res.IsES, lightColor: lightColor,
                        cascadedShadow: null);

                    // 3. Planet terrain (if any)
                    if (res.PlanetTerrain != null && PlanetTerrain.ActivePlanets.Count > 0)
                    {
                        foreach (var planet in PlanetTerrain.ActivePlanets)
                        {
                            if (planet?.Config == null) continue;
                            var pc = planet.GetWorldCenter();
                            var atmo = ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
                            RenderPlanetTerrain(gl, res.PlanetTerrain, res.Cache, faceView, faceProj, planet, atmo,
                                lightDir, diffuseK, probePos, pc, shadowFBO, shadowVP);
                        }
                    }
                }

                gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                    TextureTarget.TextureCubeMapPositiveX, 0, 0);

                SH9 probeSH = default;
                int ggxMaxMip = 0;
                bool filtered = ggx && EnvironmentLighting.FilterInto(gl, res.FsQuad, renderCube, targetCubemap, out ggxMaxMip, out probeSH);
                if (filtered)
                {
                    targetState.GgxFiltered = true;
                    targetState.MaxMip = ggxMaxMip;
                    targetState.HasAmbientSH = wantSH;
                }
                else
                {
                    if (ggx)
                    {
                        // Filter failed: fall back to a box chain of the scratch capture.
                        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, res.ProbeCaptureFbo);
                        CopyCubeLevel0(gl, renderCube, targetCubemap);
                    }
                    // Box-filtered mip chain (legacy).
                    gl.BindTexture(TextureTarget.TextureCubeMap, targetCubemap.Handle);
                    gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMaxLevel, 1000);
                    gl.GenerateMipmap(TextureTarget.TextureCubeMap);
                    gl.BindTexture(TextureTarget.TextureCubeMap, 0);
                    targetState.GgxFiltered = false;
                    targetState.MaxMip = 0;
                    targetState.HasAmbientSH = wantSH && EnvironmentLighting.ComputeSH(gl, res.FsQuad, targetCubemap, out probeSH);
                }
                targetState.AmbientSH = probeSH;

                target.MarkCaptured(gl);
            }
            finally
            {
                s_suppressEnvMap = prevSuppress;
                HdrOutputActive = prevHdr;
                DebugViewMode = prevDebug;

                // Restore caller framebuffer, draw buffers, viewport, and FrameGlobals UBO
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFb);
                GPUFramebuffer.DrawColorTo(gl, (uint)prevFb);
                gl.Viewport(prevViewport[0], prevViewport[1], (uint)Math.Max(1, prevViewport[2]), (uint)Math.Max(1, prevViewport[3]));
                globals.RestoreFrame(in savedFrame);
            }
        }

        // ---------- Internal traversal ----------

        private struct CachedRenderable
        {
            public GameObject GO;
            public MeshFilter MF;
            public MeshRenderer MR;
            public Mesh Mesh;
            public SN.Matrix4x4 World;
            public Sphere LocalSphere;
            public Terrain? Terrain;
            public Tree? Tree;
            public TreeLOD? TreeLOD;
            public Water? Water;
        }

        [ThreadStatic] private static List<CachedRenderable>? s_frameRenderables;
        [ThreadStatic] private static StaticRenderBvh? s_frameRenderBvh;
        [ThreadStatic] private static List<int>? s_bvhQueryScratch;
        [ThreadStatic] private static long s_bvhFrame = -1;
        [ThreadStatic] private static long s_bvhSceneGen = -1;
        [ThreadStatic] private static bool s_bvhSkipVeg;
        [ThreadStatic] private static int s_bvhRebaseCount = -1;

        /// <summary>
        /// Collect visible draw items using a per-frame <see cref="StaticRenderBvh"/> when the scene has
        /// at least <see cref="StaticRenderBvh.BvhThreshold"/> renderables (reused across GBuffer, ForwardOverlays,
        /// and multi-pass views in the same frame), falling back directly to linear traversal for small scenes.
        /// </summary>
        private static void GatherSceneDrawItems(
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            Plane[] planes,
            List<DrawItem> opaque,
            List<DrawItem> transparent,
            bool allowReuse)
        {
            var renderables = s_frameRenderables ??= new List<CachedRenderable>(256);
            var bvh = s_frameRenderBvh ??= new StaticRenderBvh();
            long curFrame = Time.frameCount;
            long curGen = SceneService.SceneGeneration;
            int curRebase = FloatingOrigin.RebaseCount;

            bool cacheValid = allowReuse
                && s_bvhFrame == curFrame
                && s_bvhSceneGen == curGen
                && s_bvhSkipVeg == SkipPlanetVegetationDraws
                && s_bvhRebaseCount == curRebase
                && renderables.Count >= StaticRenderBvh.BvhThreshold
                && bvh.UsesBvh;

            if (!cacheValid)
            {
                renderables.Clear();
                bvh.Clear();
                var roots = SceneService.Root;
                for (int r = 0; r < roots.Count; r++)
                    CollectRenderables(roots[r], SN.Matrix4x4.Identity, renderables);

                if (renderables.Count >= StaticRenderBvh.BvhThreshold)
                {
                    for (int i = 0; i < renderables.Count; i++)
                    {
                        var cr = renderables[i];
                        StaticRenderBvh.SphereToWorldAabb(cr.LocalSphere.Center, cr.LocalSphere.Radius, in cr.World, out var bMin, out var bMax);
                        bvh.Add(i, bMin, bMax);
                    }
                    bvh.Build();
                }

                s_bvhFrame = curFrame;
                s_bvhSceneGen = curGen;
                s_bvhSkipVeg = SkipPlanetVegetationDraws;
                s_bvhRebaseCount = curRebase;
            }

            if (bvh.UsesBvh)
            {
                Span<SN.Vector4> planeVecs = stackalloc SN.Vector4[planes.Length];
                for (int i = 0; i < planes.Length; i++)
                    planeVecs[i] = new SN.Vector4(planes[i].A, planes[i].B, planes[i].C, planes[i].D);

                var hits = s_bvhQueryScratch ??= new List<int>(256);
                bvh.QueryFrustum(planeVecs, hits);

                for (int h = 0; h < hits.Count; h++)
                {
                    var cr = renderables[hits[h]];
                    if (!cr.GO.Enabled || !cr.MF.Enabled || !cr.MR.Enabled || cr.MR.Wireframe) continue;
                    var world = cr.GO.Transform.LocalToWorldMatrix;
                    var sph = cr.LocalSphere;
                    if (!SphereInsideFrustum(ref sph, world, planes)) continue;
                    EmitDrawItem(in cr, in world, in view, in proj, opaque, transparent);
                }
                return;
            }

            // Linear fallback for small scenes (< 64 renderables) — zero BVH overhead.
            for (int i = 0; i < renderables.Count; i++)
            {
                var cr = renderables[i];
                var sph = cr.LocalSphere;
                if (!SphereInsideFrustum(ref sph, cr.World, planes)) continue;
                EmitDrawItem(in cr, in cr.World, in view, in proj, opaque, transparent);
            }
        }

        private static void CollectRenderables(GameObject go, in SN.Matrix4x4 parentWorld, List<CachedRenderable> dst)
        {
            if (!go.Enabled) return;
            if (go.Name != null && (go.Name.StartsWith("PlanetChunk_") || go.Name == "PlanetWater"))
                return;
            if (SkipPlanetVegetationDraws && IsPlanetVegetationDrawName(go.Name))
                return;
            if (go.Name != null && go.Name.StartsWith("chunk_"))
            {
                var bh = go.Behaviors;
                for (int k = 0; k < bh.Count; k++)
                    if (bh[k] is MeshRenderer cmr) { if (!cmr.Enabled) return; break; }
            }

            var world = TransformUtil.WorldFromTransform(go.Transform) * parentWorld;

            Terrain? terrain = null;
            Tree? tree = null;
            TreeLOD? treeLod = null;
            Water? water = null;
            foreach (var b in go.Behaviors.Each())
            {
                if (terrain == null && b is Terrain tt && tt.Enabled) terrain = tt;
                if (tree == null && b is Tree tr && tr.Enabled) tree = tr;
                if (treeLod == null && b is TreeLOD tl && tl.Enabled) treeLod = tl;
                if (water == null && b is Water w && w.Enabled) water = w;
            }
            if (terrain == null && go.Parent != null)
            {
                foreach (var b in go.Parent.Behaviors.Each())
                    if (b is Terrain tt && tt.Enabled) { terrain = tt; break; }
            }
            if (tree == null)
            {
                var ancestor = go.Parent;
                int hops = 0;
                while (ancestor != null && tree == null && hops < 6)
                {
                    foreach (var b in ancestor.Behaviors.Each())
                        if (b is Tree tr && tr.Enabled) { tree = tr; break; }
                    ancestor = ancestor.Parent;
                    hops++;
                }
            }

            var behaviors = go.Behaviors;
            int nextMR = 0;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is MeshFilter f && f.Enabled)
                {
                    var mesh = f.Mesh;
                    if (mesh == null) continue;
                    if (!TryPairMeshRendererForFilter(behaviors, ref nextMR, mesh, out var mr) || mr == null || mr.Wireframe)
                        continue;
                    if (terrain != null && ReferenceEquals(go, terrain.gameObject) && terrain.IsChunkedRenderingActive)
                        continue;

                    dst.Add(new CachedRenderable
                    {
                        GO = go,
                        MF = f,
                        MR = mr,
                        Mesh = mesh,
                        World = world,
                        LocalSphere = GetMeshSphere(mesh),
                        Terrain = terrain,
                        Tree = tree,
                        TreeLOD = treeLod,
                        Water = water
                    });
                }
            }

            var ch = go.Children;
            for (int i = 0; i < ch.Count; i++)
                CollectRenderables(ch[i], world, dst);
        }

        private static void EmitDrawItem(
            in CachedRenderable cr,
            in SN.Matrix4x4 world,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            List<DrawItem> opaque,
            List<DrawItem> transparent)
        {
            var surface = new Size(1920, 1080);
            var lodMesh = MeshLod.EnsureProceduralLod(cr.MF, world, view, proj, surface);
            if (lodMesh == null) return;

            var mat = cr.MR.Material;
            bool isTransparent = mat?.Transparent == true || cr.MR.Color.A < 255;
            if (!isTransparent && mat != null && !string.IsNullOrWhiteSpace(mat.ShaderAssetPath))
            {
                var absShader = ResolveShaderAbsPath(mat.ShaderAssetPath);
                var schema = ShaderFileParser.GetCachedSchema(absShader);
                if (schema != null && (schema.RenderState.Queue == ShaderRenderQueue.Transparent
                    || schema.RenderState.Queue == ShaderRenderQueue.Overlay))
                {
                    isTransparent = true;
                }
            }

            float sortZ = 0f;
            if (isTransparent)
            {
                var wv = world * view;
                var centerV = SN.Vector3.Transform(cr.LocalSphere.Center, wv);
                sortZ = centerV.Z;
            }

            var skinned = cr.MR as SkinnedMeshRenderer;
            if (skinned != null)
                skinned.EnsureBoneMatrices();

            var item = new DrawItem
            {
                SortZ = sortZ,
                World = world,
                MF = cr.MF,
                MR = cr.MR,
                Mat = mat,
                IsTransparent = isTransparent,
                Terrain = cr.Terrain,
                Tree = cr.Tree,
                TreeLOD = cr.TreeLOD,
                Water = cr.Water,
                Skinned = skinned
            };

            if (isTransparent)
                transparent.Add(item);
            else
                opaque.Add(item);
        }

        private static void BindPlanetForwardLightsAndProbes(ShaderProgram planetShader, ResourceCache cache, SN.Vector3 camPos)
        {
            LightProbeVolume.BindForwardSample(planetShader, camPos);

            if (planetShader.GetUniformLocation("uPlanetClusteredLights") < 0)
                return;

            var clusters = ClusteredLightSystem.Active;
            if (clusters is { Ready: true })
            {
                planetShader.SetInt("uPlanetClusteredLights", 1);
                planetShader.SetInt("uPlanetFwdLightCount", 0);
                clusters.Bind(planetShader, 11);
                return;
            }

            // Always assign uClusterTex (sampler2D) away from texture unit 0 where uBiomeTexArray
            // (sampler2DArray) lives — otherwise OpenGL core profile rejects every planet terrain
            // draw call with GL_INVALID_OPERATION when clustered lighting is inactive (e.g. Scene View).
            cache.GetBlackTexture().Bind(TextureUnit.Texture11);
            planetShader.SetTexture("uClusterTex", 11);
            planetShader.SetInt("uPlanetClusteredLights", 0);

            var posArr = s_planetFwdPosRange ??= new SN.Vector4[ForwardLightSelector.MaxPerObject];
            var colArr = s_planetFwdColor ??= new SN.Vector4[ForwardLightSelector.MaxPerObject];
            var dirArr = s_planetFwdDirType ??= new SN.Vector4[ForwardLightSelector.MaxPerObject];
            var coneArr = s_planetFwdCone ??= new SN.Vector4[ForwardLightSelector.MaxPerObject];

            int maxLights = ProjectQualitySettings.Current.EffectiveLightsPerObject(ForwardLightSelector.MaxPerObject);
            int count = 0;
            Span<float> scores = stackalloc float[ForwardLightSelector.MaxPerObject];
            var lights = Light.AllLights;
            for (int i = 0; i < lights.Count; i++)
            {
                var l = lights[i];
                if (l is not { IsActiveAndEnabled: true, gameObject: not null }) continue;
                if (l.Type == LightType.Directional || l.Intensity <= 0.01f || l.Range <= 0.05f) continue;

                var lp = l.GetWorldPosition();
                float dist = SN.Vector3.Distance(camPos, lp);
                float score = l.GetShaderIntensity() / MathF.Max(1f, dist - l.Range * 0.5f + 1f);

                int slot = count;
                if (count < maxLights)
                {
                    count++;
                }
                else
                {
                    int worst = 0;
                    for (int k = 1; k < maxLights; k++)
                        if (scores[k] < scores[worst]) worst = k;
                    if (score <= scores[worst]) continue;
                    slot = worst;
                }

                scores[slot] = score;
                var col = ProjectQualitySettings.ColorToShader(l.GetFilteredColor01());
                posArr[slot] = new SN.Vector4(lp, l.Range);
                colArr[slot] = new SN.Vector4(col, l.GetShaderIntensity());
                bool isSpot = l.Type == LightType.Spot;
                var dir = isSpot ? l.GetWorldDirection() : -SN.Vector3.UnitY;
                dir = dir.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(dir) : -SN.Vector3.UnitZ;
                dirArr[slot] = new SN.Vector4(dir, isSpot ? 1f : 0f);
                float cosIn = isSpot ? MathF.Cos(Math.Clamp(l.InnerAngle, 0.5f, 89f) * MathF.PI / 180f) : 1f;
                float cosOut = isSpot ? MathF.Cos(Math.Clamp(l.OuterAngle, 1f, 90f) * MathF.PI / 180f) : 0f;
                coneArr[slot] = new SN.Vector4(cosIn, cosOut, -1f, l.GetFalloffMode(ProjectQualitySettings.LinearActive));
            }

            planetShader.SetInt("uPlanetFwdLightCount", count);
            if (count > 0)
            {
                planetShader.SetVector4Array("uPlanetFwdPosRange", posArr.AsSpan(0, count));
                planetShader.SetVector4Array("uPlanetFwdColor", colArr.AsSpan(0, count));
                planetShader.SetVector4Array("uPlanetFwdDirType", dirArr.AsSpan(0, count));
                planetShader.SetVector4Array("uPlanetFwdCone", coneArr.AsSpan(0, count));
            }
        }

        private static void GatherDrawItems(
            GameObject go,
            in SN.Matrix4x4 parentWorld,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            Plane[] planes,
            List<DrawItem> opaque,
            List<DrawItem> transparent)
        {
            if (!go.Enabled) return;

            // Skip planet chunks and water — they're rendered by the dedicated planet pipeline.
            if (go.Name != null && (go.Name.StartsWith("PlanetChunk_") || go.Name == "PlanetWater"))
                return;

            if (SkipPlanetVegetationDraws && IsPlanetVegetationDrawName(go.Name))
                return;

            // Fast skip for vegetation chunks whose MeshRenderer was disabled by distance culling.
            if (go.Name.StartsWith("chunk_"))
            {
                var bh = go.Behaviors;
                for (int k = 0; k < bh.Count; k++)
                    if (bh[k] is MeshRenderer cmr) { if (!cmr.Enabled) return; break; }
            }

            var world = TransformUtil.WorldFromTransform(go.Transform) * parentWorld;

            // Detect terrain component on this GO or its parent (for splatmap shader path)
            // Chunks are children of the terrain GO but don't have a Terrain component themselves.
            Terrain? terrain = null;
            Tree? tree = null;
            TreeLOD? treeLod = null;
            Water? water = null;
            foreach (var b in go.Behaviors.Each())
            {
                if (terrain == null && b is Terrain tt && tt.Enabled) terrain = tt;
                if (tree == null && b is Tree tr && tr.Enabled) tree = tr;
                if (treeLod == null && b is TreeLOD tl && tl.Enabled) treeLod = tl;
                if (water == null && b is Water w && w.Enabled) water = w;
            }
            if (terrain == null && go.Parent != null)
            {
                foreach (var b in go.Parent.Behaviors.Each())
                    if (b is Terrain tt && tt.Enabled) { terrain = tt; break; }
            }
            if (tree == null)
            {
                var ancestor = go.Parent;
                int hops = 0;
                while (ancestor != null && tree == null && hops < 6)
                {
                    foreach (var b in ancestor.Behaviors.Each())
                    {
                        if (b is Tree tr && tr.Enabled)
                        {
                            tree = tr;
                            break;
                        }
                    }
                    ancestor = ancestor.Parent;
                    hops++;
                }
            }

            // Iterate behaviors once, pairing MeshFilters with MeshRenderers in order.
            // Avoids per-call list allocations — use index tracking instead.
            var behaviors = go.Behaviors;
            int nextMR = 0; // tracks which MeshRenderer index to pair with next MeshFilter
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is MeshFilter f && f.Enabled)
                {
                    var mesh = f.Mesh;
                    if (mesh == null) continue;
                    if (!TryPairMeshRendererForFilter(behaviors, ref nextMR, mesh, out var mr) || mr == null || mr.Wireframe)
                        continue;

                    // Chunked terrain: parent GO keeps MeshFilter + MeshRenderer enabled (serialized). The actual
                    // surface is drawn per Chunk_* child; skip the full-res parent mesh to avoid double draws.
                    if (terrain != null && ReferenceEquals(go, terrain.gameObject) && terrain.IsChunkedRenderingActive)
                        continue;

                    var sph = GetMeshSphere(mesh);
                    if (!SphereInsideFrustum(ref sph, world, planes)) continue;

                    // LOD
                    var surface = new Size(1920, 1080);
                    var lodMesh = MeshLod.EnsureProceduralLod(f, world, view, proj, surface);
                    if (lodMesh == null) continue;

                    // Direct property access — no reflection, no pixel scanning.
                    var mat = mr.Material;
                    bool isTransparent = mat?.Transparent == true || mr.Color.A < 255;
                    if (!isTransparent && mat != null && !string.IsNullOrWhiteSpace(mat.ShaderAssetPath))
                    {
                        var absShader = ResolveShaderAbsPath(mat.ShaderAssetPath);
                        var schema = ShaderFileParser.GetCachedSchema(absShader);
                        if (schema != null && (schema.RenderState.Queue == ShaderRenderQueue.Transparent
                            || schema.RenderState.Queue == ShaderRenderQueue.Overlay))
                        {
                            isTransparent = true;
                        }
                    }

                    float sortZ = 0f;
                    if (isTransparent)
                    {
                        var wv = world * view;
                        var centerV = SN.Vector3.Transform(sph.Center, wv);
                        sortZ = centerV.Z;
                    }

                    // Ensure bone matrices are computed for skinned meshes (editor doesn't run Start/LateUpdate)
                    var skinned = mr as SkinnedMeshRenderer;
                    if (skinned != null)
                        skinned.EnsureBoneMatrices();

                    var item = new DrawItem
                    {
                        SortZ = sortZ,
                        World = world,
                        MF = f,
                        MR = mr,
                        Mat = mat,
                        IsTransparent = isTransparent,
                        Terrain = terrain,
                        Tree = tree,
                        TreeLOD = treeLod,
                        Water = water,
                        Skinned = skinned
                    };

                    if (isTransparent)
                        transparent.Add(item);
                    else
                        opaque.Add(item);
                }
            }

            var ch = go.Children;
            for (int i = 0; i < ch.Count; i++)
                GatherDrawItems(ch[i], world, view, proj, planes, opaque, transparent);
        }

        /// <summary>
        /// Foliage and opacity-mapped cards need alpha cutout. A solid wall must not.
        /// </summary>
        static bool MaterialWantsCutout(Material mat)
        {
            string name = mat.Name ?? "";
            if (name.Contains("leaf", StringComparison.OrdinalIgnoreCase)
                || name.Contains("grass", StringComparison.OrdinalIgnoreCase)
                || name.Contains("foliage", StringComparison.OrdinalIgnoreCase)
                || name.Contains("frond", StringComparison.OrdinalIgnoreCase)
                || name.Contains("plant", StringComparison.OrdinalIgnoreCase))
                return true;
            var textures = mat.Textures;
            for (int i = 0; i < textures.Count; i++)
            {
                if (textures[i] is not RuntimeTexSlot slot)
                    continue;
                string usage = slot.Usage ?? "";
                if (usage.Contains("opacity", StringComparison.OrdinalIgnoreCase)
                    || usage.Contains("alpha", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        [ThreadStatic] static ShaderProgram? s_passBoundProgram;

        static void EnsureStandardPassState(GL gl, ShaderProgram shader, in RenderContext ctx)
        {
            if (ReferenceEquals(s_passBoundProgram, shader)) return;
            s_passBoundProgram = shader;
            var loc = StandardDrawLocations.For(shader);
            if (ctx.DrawPass == StandardDrawPass.GBuffer || ctx.DrawPass == StandardDrawPass.ForwardVelocity)
                return;

            shader.SetInt(loc.HdrOutput, HdrOutputActive ? 1 : 0);
            shader.SetInt(loc.DebugViewMode, (int)DebugViewMode);
            if (ctx.CascadedShadow != null || ctx.ShadowFBO?.DepthTexture != null)
            {
                shader.SetFloat(loc.ShadowBias, 0.008f);
                shader.SetVector3(loc.SunDir, ctx.SunShineDir);
                BindShadowMapsToShader(shader, ctx.ShadowFBO, ctx.CascadedShadow, 7);
            }
            BindEnvMapToShader(gl, shader, ctx.CamPos, 12, secondUnit: 14);
            if (ctx.ForwardLights)
            {
                LocalShadowAtlas.BindActive(gl, shader, 13);
                if (ClusteredLightSystem.Active is { Ready: true } clusters)
                    clusters.Bind(shader, ForwardClusterUnit);
            }
        }

        private static void DrawMeshItem(
            GL gl,
            ShaderProgram shader,
            ResourceCache cache,
            in DrawItem item,
            in RenderContext ctx)
        {
            var mesh = item.MF.Mesh;
            if (mesh == null) return;

            // Normal-mapped and custom-shader draws read the vertex tangent (location 9).
            if (!mesh.TangentsRequested && MeshTangents.VertexTangentsEnabled
                && (MeshTangents.MaterialHasNormalMap(item.Mat) || !string.IsNullOrWhiteSpace(item.Mat?.ShaderAssetPath)))
                mesh.RequestTangents();
            var gpuMesh = cache.GetMesh(mesh);

            // ── Custom shader path ──
            // If the material references a .shader file, try to use it instead of the standard shader.
            // Skipped when ForceStandardShader is set (e.g., G-buffer pass in deferred pipeline).
            var mat = item.Mat;
            if (!ctx.ForceStandardShader && mat != null && !string.IsNullOrWhiteSpace(mat.ShaderAssetPath))
            {
                string? absPath = ResolveShaderAbsPath(mat.ShaderAssetPath);
                if (!string.IsNullOrWhiteSpace(absPath))
                {
                    var schema = ShaderFileParser.GetCachedSchema(absPath);
                    var customShader = CustomShaderCache.GetOrCompile(absPath, gl, ShaderPassType.Forward, ctx.IsES);
                    if (customShader != null)
                    {
                        DrawWithCustomShader(gl, customShader, schema, cache, item, gpuMesh, in ctx);
                        StandardMaterialDraw.InvalidateBind();
                        s_passBoundProgram = null;
                        // Restore the standard shader for subsequent draws.
                        // FrameGlobals & LightingGlobals live in UBOs so point lights, camera, and
                        // shadow state remain intact without clobbering them!
                        ctx.StandardShader.Use();
                        if (ctx.CascadedShadow != null || ctx.ShadowFBO?.DepthTexture != null)
                            BindShadowMapsToShader(ctx.StandardShader, ctx.ShadowFBO, ctx.CascadedShadow, 7);
                        BindEnvMapToShader(gl, ctx.StandardShader, ctx.CamPos, 12, secondUnit: 14);
                        if (ctx.ForwardLights)
                            LocalShadowAtlas.BindActive(gl, ctx.StandardShader, 13);
                        return;
                    }
                }
            }

            // ── Standard shader path ──
            shader = StandardMaterialDraw.SelectProgram(gl, shader, mat, ctx.DrawPass, ctx.MotionVectors);
            shader.Use();
            var loc = StandardDrawLocations.For(shader);

            SN.Matrix4x4 prevModel = item.World;
            if (ctx.MotionVectors)
            {
                bool skinnedMv = item.Skinned != null && item.Skinned.HasValidBoneMatrices;
                var curBones = skinnedMv
                    ? item.Skinned!.BoneMatrices!.AsSpan(0, Math.Min(item.Skinned.BoneMatrices!.Length, BoneUniformLimit(ctx.IsES)))
                    : default;
                object mvKey = (object?)item.Skinned ?? item.MR;
                prevModel = MotionVectorStore.PreviousModelOrCurrent(mvKey, in item.World);
                MotionVectorStore.BindPrevious(ctx.Globals, shader, mvKey, in item.World, curBones);
            }

            if (ctx.ForwardLights)
            {
                WorldSphere(mesh, in item.World, out var boundsCenter, out float boundsRadius);
                ApplyForwardLights(shader, boundsCenter, boundsRadius);
            }
            else
            {
                shader.SetInt(loc.FwdLightMode, 0);
            }

            // Normal matrix = transpose(inverse(model))
            SN.Matrix4x4.Invert(item.World, out var invWorld);
            var normalMatrix = SN.Matrix4x4.Transpose(invWorld);

            // Material properties
            float r = 1f, g2 = 1f, b = 1f, a = 1f;
            float roughness = 0.5f, metallic = 0f, alphaCutoff = 0f;
            bool transparent = item.IsTransparent;
            bool doubleSided = item.MR.DoubleSided;

            if (mat != null)
            {
                r = mat.BaseColor.R / 255f;
                g2 = mat.BaseColor.G / 255f;
                b = mat.BaseColor.B / 255f;
                a = mat.BaseColor.A / 255f;
                roughness = mat.Roughness;
                metallic = mat.Metallic;
                alphaCutoff = mat.AlphaCutoff;
                transparent = mat.Transparent || transparent;
                // Solid shells (building walls) must not punch through to a glass mesh
                // behind them. Alpha cutout stays for foliage and real opacity maps.
                if (!transparent && alphaCutoff > 0.0005f && !MaterialWantsCutout(mat))
                {
                    alphaCutoff = 0f;
                    doubleSided = true;
                }
            }

            // Apply MeshRenderer tint
            var tint = item.MR.Color;
            r *= tint.R / 255f;
            g2 *= tint.G / 255f;
            b *= tint.B / 255f;
            a *= tint.A / 255f;

            // For blended transparency: if the material says transparent but computed
            // alpha is fully opaque (no texture alpha / no base-color alpha), apply a
            // sensible default so the user can actually see through it.
            if (transparent && a >= 1.0f)
                a = 0.35f;

            // Blended transparency: discard nearly invisible pixels; keep material cutout
            // threshold for the opaque pass (shader uses mat.AlphaCutoff when not transparent).
            if (transparent)
                alphaCutoff = 0.01f;

            ToShaderColor(ref r, ref g2, ref b);

            // Emissive
            float emR = 0f, emG = 0f, emB = 0f, emIntensity = 0f;
            if (mat != null && mat.EmissiveIntensity > 0f)
            {
                emR = mat.EmissiveColor.R / 255f;
                emG = mat.EmissiveColor.G / 255f;
                emB = mat.EmissiveColor.B / 255f;
                emIntensity = mat.EmissiveIntensity;
                ToShaderColor(ref emR, ref emG, ref emB);
            }

            // Cull face
            if (doubleSided)
                gl.Disable(EnableCap.CullFace);
            else
            {
                gl.Enable(EnableCap.CullFace);
                gl.CullFace(item.MR.InvertFrontFace ? TriangleFace.Front : TriangleFace.Back);
            }

            // Wind / vegetation uniforms
            bool foliage = ctx.PlanetFoliagePass
                || (item.Tree != null && item.Tree.IsVegetation);
            int vegetation = 0;
            float rain = 0f, wetness = 0f, snow = 0f, cloudiness = 0f, windStrength = 0f, sunIntensityDraw = 1f, prevWindTime = 0f;
            if (foliage)
            {
                PlanetVegetationSystem.TryGetActiveFoliageEnvironment(
                    out wetness, out snow, out rain, out cloudiness,
                    out float windMul, out float sunIntensity, out float atmoAmbient);
                float sway = item.Tree != null ? item.Tree.WindSway : 0.35f;
                float speed = item.Tree != null ? item.Tree.WindSpeed : 0.55f;
                float wind = WindSystem.GetCurrentStrength()
                    * Math.Clamp(sway, 0.08f, 0.55f)
                    * Math.Clamp(windMul, 0.35f, 1.15f);
                // Light rain stiffens a bit — do not multiply into storm displacement.
                wind *= 1f + Math.Clamp(rain, 0f, 1f) * 0.2f;
                var windDir = WindSystem.Direction.LengthSquared() > 1e-6f
                    ? SN.Vector3.Normalize(WindSystem.Direction)
                    : SN.Vector3.UnitX;
                float windTime = WindSystem.Time * Math.Clamp(speed, 0.25f, 1.05f) * 0.45f;
                float foliageAmbient = Math.Clamp(atmoAmbient, 0.02f, 0.85f);
                ctx.Globals.UpdateWindAndAmbient(windDir, windTime, foliageAmbient);
                if (ctx.MotionVectors)
                    prevWindTime = (MotionVectorStore.Active?.PreviousWindTime ?? WindSystem.Time) * Math.Clamp(speed, 0.25f, 1.05f) * 0.45f;

                vegetation = 1;
                windStrength = Math.Clamp(wind * 4.2f, 0.04f, 0.38f);
                // Match planet day/night — no bright floors, don't pick Max(ctx, atmo).
                sunIntensityDraw = Math.Clamp(sunIntensity, 0.02f, 2f);
            }
            else
            {
                ctx.Globals.UpdateAmbientIfChanged(ctx.Ambient);
                SetPlanetPropFill(shader, ctx.CamPos);
            }
            // Bone skinning matrices (zero-allocation BoneGlobals UBO upload)
            int hasBones = 0;
            if (item.Skinned != null && item.Skinned.HasValidBoneMatrices)
            {
                hasBones = 1;
                var bones = item.Skinned.BoneMatrices!;
                int count = System.Math.Min(bones.Length, BoneUniformLimit(ctx.IsES));
                ctx.Globals.UpdateBones(bones.AsSpan(0, count));
            }

            var objectData = ObjectDraw.Pack(
                in item.World, in normalMatrix, in prevModel,
                instanced: 0, hasBones, vegetation, rain, windStrength,
                wetness, snow, cloudiness, sunIntensityDraw, prevWindTime);
            ObjectDraw.Upload(gl, shader, loc, in objectData);

            EnsureStandardPassState(gl, shader, in ctx);
            StandardMaterialDraw.BindSamplerUnits(shader);
            StandardMaterialDraw.TextureBindResult bound;
            if (!StandardMaterialDraw.TrySkipTextureBind(mat, out bound))
            {
                bound = StandardMaterialDraw.BindTextures(mat, cache);
                StandardMaterialDraw.RememberTextureBind(mat, in bound);
            }

            if (mat != null && (mat.EmissiveIntensity > 0f || bound.HasEmissive))
            {
                var em = ProjectQualitySettings.ColorToShader(
                    mat.EmissiveColor.R, mat.EmissiveColor.G, mat.EmissiveColor.B);
                emR = em.X; emG = em.Y; emB = em.Z;
                emIntensity = mat.EmissiveIntensity;
                if (bound.HasEmissive && emIntensity < 1f) emIntensity = 1f;
            }
            else
            {
                emR = emG = emB = emIntensity = 0f;
            }

            var matData = StandardMaterialDraw.Pack(
                r, g2, b, a, roughness, metallic, alphaCutoff, mat?.LumaClip ?? 0f,
                transparent, doubleSided,
                bound.HasAlbedo, bound.HasOpacity, bound.HasNormal, mat?.NormalStrength ?? 1f,
                bound.HasSpec, bound.HasMetal, bound.HasRough, bound.HasAO, bound.HasEmissive,
                !item.MR.ReceiveShadows,
                emR, emG, emB, emIntensity);
            StandardMaterialDraw.Upload(gl, shader, in matData);

            gpuMesh.Draw();
        }

        // ────────── CUSTOM SHADER DRAW ──────────

        /// <summary>
        /// Draw a mesh using a custom shader compiled from the Visual Shader Editor.
        /// Binds all available material textures (albedo, normal, specular) and sets
        private static string? ResolveShaderAbsPath(string? shaderPath)
        {
            if (string.IsNullOrWhiteSpace(shaderPath)) return null;
            try
            {
                if (System.IO.Path.IsPathRooted(shaderPath))
                {
                    var abs = System.IO.Path.GetFullPath(shaderPath);
                    return System.IO.File.Exists(abs) ? abs : (AssetPathRemap.FindExisting(shaderPath) ?? abs);
                }
                var proj = ProjectService.Current;
                if (proj != null)
                {
                    var abs = System.IO.Path.GetFullPath(System.IO.Path.Combine(proj.RootPath, shaderPath));
                    if (System.IO.File.Exists(abs)) return abs;
                }
                return AssetPathRemap.FindExisting(shaderPath) ?? shaderPath;
            }
            catch { return shaderPath; }
        }

        private static bool IsDeferredSurfaceShader(Material? mat, out string? absPath, out ParsedShaderFile? schema)
        {
            absPath = null;
            schema = null;
            if (mat == null || string.IsNullOrWhiteSpace(mat.ShaderAssetPath)) return false;

            absPath = ResolveShaderAbsPath(mat.ShaderAssetPath);
            if (string.IsNullOrWhiteSpace(absPath)) return false;

            schema = ShaderFileParser.GetCachedSchema(absPath);
            return schema != null
                && schema.IsSurfaceShader
                && schema.RenderState.Queue != ShaderRenderQueue.Transparent
                && schema.RenderState.Queue != ShaderRenderQueue.Overlay
                && schema.RenderState.Lighting != ShaderLightingModel.Unlit;
        }

        private static void BindCustomStandardTextures(
            ShaderProgram customShader,
            Material? mat,
            ResourceCache cache)
        {
            // ── Bind albedo texture → uTexture0 (unit 0) ──
            bool hasAlbedo = false;
            if (mat?.Textures != null)
            {
                for (int i = 0; i < mat.Textures.Count; i++)
                {
                    Texture2D? tex = null;
                    var slot = mat.Textures[i];
                    if (slot is RuntimeTexSlot rts)
                    {
                        var usage = rts.Usage?.ToLowerInvariant() ?? "";
                        if (usage.Contains("albedo") || usage == "" || usage.Contains("base") || usage.Contains("diff"))
                            tex = rts.Texture;
                    }
                    else if (slot is MaterialTexture mtex)
                    {
                        if (mtex.Usage == MaterialTexture.TexUsage.Albedo)
                            tex = mtex.Texture;
                    }
                    if (tex != null)
                    {
                        (slot is MaterialTexture ma0 ? cache.GetTexture(tex, ma0) : cache.GetColorTexture(tex)).Bind(TextureUnit.Texture0);
                        hasAlbedo = true;
                        break;
                    }
                }
            }
            if (!hasAlbedo) cache.GetWhiteTexture().Bind(TextureUnit.Texture0);
            customShader.SetTexture("uTexture0", 0);

            // ── Bind normal map → uTexture1 (unit 1) ──
            bool hasNormal = false;
            if (mat?.Textures != null)
            {
                for (int i = 0; i < mat.Textures.Count; i++)
                {
                    Texture2D? nTex = null;
                    var slot = mat.Textures[i];
                    if (slot is RuntimeTexSlot rts)
                    {
                        var usage = rts.Usage?.ToLowerInvariant() ?? "";
                        if (usage.Contains("normal") || usage.Contains("bump"))
                            nTex = rts.Texture;
                    }
                    else if (slot is MaterialTexture mtex)
                    {
                        if (mtex.Usage == MaterialTexture.TexUsage.Normal)
                            nTex = mtex.Texture;
                    }
                    if (nTex != null)
                    {
                        (slot is MaterialTexture mn0 ? cache.GetTexture(nTex, mn0) : cache.GetTexture(nTex)).Bind(TextureUnit.Texture1);
                        hasNormal = true;
                        break;
                    }
                }
            }
            if (!hasNormal)
                cache.GetFlatNormalTexture().Bind(TextureUnit.Texture1);
            customShader.SetTexture("uTexture1", 1);
            customShader.SetInt("uHasNormalMap", hasNormal ? 1 : 0);
            customShader.SetFloat("uNormalStrength", mat?.NormalStrength ?? 1f);

            // ── Bind specular map → uTexture2 (unit 2) ──
            bool hasSpec = false;
            if (mat?.Textures != null)
            {
                for (int i = 0; i < mat.Textures.Count; i++)
                {
                    Texture2D? sTex = null;
                    var slot = mat.Textures[i];
                    if (slot is RuntimeTexSlot rts)
                    {
                        var usage = rts.Usage?.ToLowerInvariant() ?? "";
                        if (usage.Contains("specular") || usage.Contains("spec"))
                            sTex = rts.Texture;
                    }
                    else if (slot is MaterialTexture mtex)
                    {
                        if (mtex.Usage == MaterialTexture.TexUsage.Specular)
                            sTex = mtex.Texture;
                    }
                    if (sTex != null)
                    {
                        (slot is MaterialTexture ms0 ? cache.GetTexture(sTex, ms0) : cache.GetTexture(sTex)).Bind(TextureUnit.Texture2);
                        hasSpec = true;
                        break;
                    }
                }
            }
            if (!hasSpec) cache.GetWhiteTexture().Bind(TextureUnit.Texture2);
            customShader.SetTexture("uTexture2", 2);
            customShader.SetInt("uHasSpecularMap", hasSpec ? 1 : 0);
        }

        private static void DrawSurfaceToGBuffer(
            GL gl,
            ShaderProgram gbufSurfaceShader,
            ParsedShaderFile schema,
            ResourceCache cache,
            in DrawItem item,
            in RenderContext ctx)
        {
            var mesh = item.MF.Mesh;
            if (mesh == null) return;
            if (MeshTangents.VertexTangentsEnabled) mesh.RequestTangents();
            var gpuMesh = cache.GetMesh(mesh);

            gbufSurfaceShader.Use();

            gbufSurfaceShader.SetMatrix4("uModel", item.World);
            SN.Matrix4x4.Invert(item.World, out var invWorld);
            var normalMatrix = SN.Matrix4x4.Transpose(invWorld);
            gbufSurfaceShader.SetMatrix4("uNormalMatrix", normalMatrix);

            var mat = item.Mat;
            gbufSurfaceShader.SetFloat("uRoughness", mat?.Roughness ?? 0.5f);
            gbufSurfaceShader.SetFloat("uMetallic", mat?.Metallic ?? 0f);

            BindCustomStandardTextures(gbufSurfaceShader, mat, cache);
            // Surface GBuffer header declares uniform samplerCube uEnvMap; bind it to unit 15
            // (disjoint from MaterialBinder custom units 3, 5, 6, 11..14) so it never collides with unit 0.
            BindEnvMapToShader(gl, gbufSurfaceShader, ctx.CamPos, 15);
            MaterialBinder.BindProperties(gbufSurfaceShader, mat, schema, cache);

            if (item.Skinned != null && item.Skinned.HasValidBoneMatrices)
            {
                gbufSurfaceShader.SetInt("uHasBones", 1);
                var bones = item.Skinned.BoneMatrices!;
                int boneCount = System.Math.Min(bones.Length, BoneUniformLimit(ctx.IsES));
                var boneSpan = bones.AsSpan(0, boneCount);
                if (gbufSurfaceShader.HasBoneUniformBlock)
                    ctx.Globals.UpdateBones(boneSpan);
                else
                    gbufSurfaceShader.SetMatrix4Array("uBones[0]", boneSpan);
            }
            else
            {
                gbufSurfaceShader.SetInt("uHasBones", 0);
            }

            using var stateScope = MaterialBinder.ApplyRenderState(
                gl,
                schema.RenderState,
                doubleSidedOverride: item.MR.DoubleSided,
                invertFrontFace: item.MR.InvertFrontFace,
                restoreCullEnabled: true,
                restoreCullFace: TriangleFace.Back,
                restoreDepthWrite: true,
                restoreBlend: false);

            gbufSurfaceShader.SetInt("uNoReceiveShadows", item.MR.ReceiveShadows ? 0 : 1);
            gpuMesh.Draw();
        }

        /// <summary>
        /// Draws a mesh item using a custom .shader program, binding all standard
        /// lighting/shadow uniforms, custom Material.Properties, and ShaderRenderState.
        /// </summary>
        private static void DrawWithCustomShader(
            GL gl,
            ShaderProgram customShader,
            ParsedShaderFile? schema,
            ResourceCache cache,
            in DrawItem item,
            GPUMesh gpuMesh,
            in RenderContext ctx)
        {
            customShader.Use();

            // Ensure LightingGlobals has the scene ambient (in case previous draw was foliage)
            ctx.Globals.UpdateAmbientIfChanged(ctx.Ambient);

            // ── Vertex uniforms ──
            customShader.SetMatrix4("uModel", item.World);

            // Normal matrix = transpose(inverse(model))
            SN.Matrix4x4.Invert(item.World, out var invWorld);
            var normalMatrix = SN.Matrix4x4.Transpose(invWorld);
            customShader.SetMatrix4("uNormalMatrix", normalMatrix);

            // Legacy custom shaders that don't declare FrameGlobals / LightingGlobals UBO blocks
            // still receive the classic uniform names for 100% backward compatibility.
            if (!customShader.HasFrameUniformBlock)
            {
                customShader.SetMatrix4("uView", ctx.View);
                customShader.SetMatrix4("uProjection", ctx.Proj);
                customShader.SetMatrix4("uProj", ctx.Proj);
                customShader.SetVector3("uCameraPos", ctx.CamPos);
                customShader.SetVector3("uCamPos", ctx.CamPos);
                customShader.SetFloat("uTime", WindSystem.Time);
            }

            if (!customShader.HasLightingUniformBlock)
            {
                customShader.SetMatrix4("uLightSpaceMatrix", ctx.ShadowVP);
                customShader.SetMatrix4("uShadowVP", ctx.ShadowVP);
                // Both the standard shader and custom shaders use the same convention:
                // uLightDir = direction FROM the light (the "shine" direction).
                // Shaders negate internally: dot(N, -uLightDir) or vec3 L = normalize(-uLightDir).
                customShader.SetVector3("uLightDir", ctx.LightDir);
                customShader.SetVector3("uLightColor", ProjectQualitySettings.ColorToShader(ctx.LightColor));
                customShader.SetFloat("uLightIntensity", ctx.DiffuseK);
                customShader.SetFloat("uDiffuseK", ctx.DiffuseK);
                customShader.SetFloat("uAmbient", GlobalUniforms.AmbientToShader(ctx.Ambient));
            }

            // Material properties
            var mat = item.Mat;
            float roughness = mat?.Roughness ?? 0.5f;
            float metallic = mat?.Metallic ?? 0f;
            customShader.SetFloat("uRoughness", roughness);
            customShader.SetFloat("uMetallic", metallic);

            // Standard material texture slots (units 0, 1, 2)
            BindCustomStandardTextures(customShader, mat, cache);

            // ── Bind shadow map(s) → units 7..10 (CSM) or unit 7 (single) + unit 4 (legacy custom) ──
            bool legacyShadowSampler = false;
            if (ctx.CascadedShadow != null)
            {
                BindCascadeShadowUniforms(customShader, ctx.CascadedShadow, 7);
                if (!customShader.HasLightingUniformBlock)
                    customShader.SetInt("uHasShadow", 1);
                customShader.SetFloat("uShadowBias", 0.008f);
                customShader.SetVector3("uSunDir", ctx.SunShineDir);
            }
            else if (ctx.ShadowFBO?.DepthTexture != null)
            {
                int unit = customShader.HasLightingUniformBlock ? 7 : 4;
                ctx.ShadowFBO.DepthTexture.Bind(TextureUnit.Texture0 + unit);
                // Legacy custom shaders read raw depth through a plain sampler2D: override the compare state for this draw.
                if (!customShader.HasLightingUniformBlock)
                {
                    gl.BindSampler(4, ShadowSampling.GetRawDepthSampler(gl));
                    legacyShadowSampler = true;
                }
                customShader.SetTexture("uShadowMap", unit);
                customShader.SetTexture("uShadowMapC1", unit);
                customShader.SetTexture("uShadowMapC2", unit);
                customShader.SetTexture("uShadowMapC3", unit);
                if (!customShader.HasLightingUniformBlock)
                    customShader.SetInt("uHasShadow", 1);
                customShader.SetFloat("uShadowBias", 0.008f);
                customShader.SetVector3("uSunDir", ctx.SunShineDir);
            }
            else if (!customShader.HasLightingUniformBlock)
            {
                customShader.SetInt("uHasShadow", 0);
            }

            // ReflectionProbe cubemap IBL → unit 15 (disjoint from MaterialBinder units 3,5,6,11..14)
            BindEnvMapToShader(gl, customShader, ctx.CamPos, 15);
            customShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);

            // Dynamic Material.Properties overrides + schema defaults (safe units 3, 5, 6, 11..14)
            MaterialBinder.BindProperties(customShader, mat, schema, cache);

            // GPU skinning: upload to BoneGlobals UBO when declared, or fall back to zero-alloc
            // SetMatrix4Array("uBones[0]", ...) for legacy custom shaders.
            if (item.Skinned != null && item.Skinned.HasValidBoneMatrices)
            {
                customShader.SetInt("uHasBones", 1);
                var bones = item.Skinned.BoneMatrices!;
                int boneCount = System.Math.Min(bones.Length, BoneUniformLimit(ctx.IsES));
                var boneSpan = bones.AsSpan(0, boneCount);
                if (customShader.HasBoneUniformBlock)
                    ctx.Globals.UpdateBones(boneSpan);
                else
                    customShader.SetMatrix4Array("uBones[0]", boneSpan);
            }
            else
                customShader.SetInt("uHasBones", 0);

            using var stateScope = MaterialBinder.ApplyRenderState(
                gl,
                schema?.RenderState,
                doubleSidedOverride: item.MR.DoubleSided,
                invertFrontFace: item.MR.InvertFrontFace,
                restoreCullEnabled: true,
                restoreCullFace: TriangleFace.Back,
                restoreDepthWrite: !item.IsTransparent,
                restoreBlend: item.IsTransparent);

            customShader.SetInt("uNoReceiveShadows", item.MR.ReceiveShadows ? 0 : 1);
            gpuMesh.Draw();
            if (legacyShadowSampler)
                gl.BindSampler(4, 0);
        }

        // ────────── TERRAIN SPLATMAP DRAW (batched) ──────────

        /// <summary>
        /// Bind per-terrain state: splatmaps, layer textures, tiling uniforms.
        /// Call once per unique Terrain before drawing its chunks.
        /// </summary>
        private static void BindTerrainState(GL gl, ShaderProgram shader, ResourceCache cache, Terrain terrain)
        {
            // Ensure splatmaps
            terrain.EnsureSplatmaps();

            // Get per-context splatmap textures. NeedsUpload is true when this context's
            // cached version doesn't match the terrain's current SplatmapVersion.
            var (splat0, splat1, needsUpload) = cache.GetTerrainSplatTextures(terrain);

            // Upload if textures are new for this context OR if terrain data changed
            if (needsUpload)
            {
                splat0.UploadFloat(terrain.Splatmap0!, terrain.ResX, terrain.ResZ);
                splat1.UploadFloat(terrain.Splatmap1!, terrain.ResX, terrain.ResZ);
                cache.SetTerrainSplatVersion(terrain, terrain.SplatmapVersion);
            }

            // Bind splatmaps on units 0, 1
            splat0.Bind(TextureUnit.Texture0);
            shader.SetTexture("uSplatmap0", 0);
            splat1.Bind(TextureUnit.Texture1);
            shader.SetTexture("uSplatmap1", 1);

            // Layer count + per-layer scalars + GL_TEXTURE_2D_ARRAY bindings (units 2 & 3)
            int layerCount = Math.Min(terrain.Layers.Count, 8);
            shader.SetInt("uLayerCount", layerCount);

            var albedoTextures = new Texture2D?[8];
            var normalTextures = new Texture2D?[8];

            for (int i = 0; i < 8; i++)
            {
                if (i < layerCount)
                {
                    var layer = terrain.Layers[i];
                    if (!string.IsNullOrEmpty(layer.TexturePath))
                        albedoTextures[i] = TryLoadLayerTexture(layer.TexturePath);
                    if (!string.IsNullOrEmpty(layer.NormalMapPath))
                        normalTextures[i] = TryLoadLayerTexture(layer.NormalMapPath);

                    shader.SetFloat(s_tilingNames[i], layer.Tiling);
                    shader.SetFloat(s_roughNames[i], layer.Roughness);
                    shader.SetFloat(s_metalNames[i], layer.Metallic);
                    shader.SetInt(s_hasNormalNames[i], normalTextures[i] != null ? 1 : 0);
                }
                else
                {
                    shader.SetInt(s_hasNormalNames[i], 0);
                }
            }

            // Units: 0..1 splatmaps, 2 albedo array (8 layers), 3 normal array (8 layers), 7..10 CSM shadows = 8 units total.
            int targetSize = cache.IsESContext ? 512 : 1024;
            string keyPrefix = $"terrain:{RuntimeHelpers.GetHashCode(terrain)}";

            var albedoArray = cache.GetOrCreateTexture2DArray(
                keyPrefix + ":albedo", albedoTextures, targetSize, 255, 255, 255, 255);
            albedoArray.Bind(TextureUnit.Texture2);
            shader.SetTexture("uLayerAlbedos", 2);

            var normalArray = cache.GetOrCreateTexture2DArray(
                keyPrefix + ":normal", normalTextures, targetSize, 128, 128, 255, 255);
            normalArray.Bind(TextureUnit.Texture3);
            shader.SetTexture("uLayerNormals", 3);
        }

        /// <summary>
        /// Draw a single terrain chunk. Only sets per-chunk state (model matrix).
        /// Assumes BindTerrainState was already called for this chunk's terrain.
        /// </summary>
        private static void DrawTerrainChunk(GL gl, ShaderProgram shader, ResourceCache cache, in DrawItem item)
        {
            var mesh = item.MF.Mesh;
            if (mesh == null) return;

            var gpuMesh = cache.GetMesh(mesh);

            // Per-chunk: model matrix + normal matrix
            shader.SetMatrix4("uModel", item.World);
            SN.Matrix4x4.Invert(item.World, out var invWorld);
            shader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invWorld));

            // Base color fallback
            var mat = item.Mat;
            float r = 1f, g2 = 1f, b = 1f, a = 1f;
            if (mat != null)
            {
                r = mat.BaseColor.R / 255f; g2 = mat.BaseColor.G / 255f;
                b = mat.BaseColor.B / 255f; a = mat.BaseColor.A / 255f;
            }
            var tint = item.MR.Color;
            r *= tint.R / 255f; g2 *= tint.G / 255f; b *= tint.B / 255f; a *= tint.A / 255f;
            ToShaderColor(ref r, ref g2, ref b);
            shader.SetVector4("uBaseColor", r, g2, b, a);

            gpuMesh.Draw();
        }

        // Cache loaded layer textures by path
        private static readonly Dictionary<string, Texture2D?> s_layerTextureCache = new();

        private static string? ResolveTexturePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            try
            {
                // 1) Absolute path as-is
                if (System.IO.Path.IsPathRooted(path))
                {
                    string abs = System.IO.Path.GetFullPath(path);
                    if (System.IO.File.Exists(abs)) return abs;
                }

                // 2) Project-relative path (preferred)
                var proj = ProjectService.Current;
                if (proj != null)
                {
                    string fromProj = System.IO.Path.GetFullPath(System.IO.Path.Combine(proj.RootPath, path));
                    if (System.IO.File.Exists(fromProj)) return fromProj;
                }

                // 3) Current working directory relative
                string fromCwd = System.IO.Path.GetFullPath(path);
                if (System.IO.File.Exists(fromCwd)) return fromCwd;

                // 4) App base directory relative (e.g. bin/Debug launch)
                string fromBase = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, path));
                if (System.IO.File.Exists(fromBase)) return fromBase;

                // 5) If stored as Assets/..., walk parent directories to find project root
                string norm = path.Replace('\\', '/');
                if (norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
                    while (dir != null)
                    {
                        string candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir.FullName, path));
                        if (System.IO.File.Exists(candidate)) return candidate;
                        dir = dir.Parent;
                    }
                }

                // 6) Absolute path from another machine: the same asset under this project's Assets
                return AssetPathRemap.FindExisting(path);
            }
            catch { }

            return null;
        }

        private static readonly ConcurrentDictionary<string, Texture2D?> s_asyncBiomeTex = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> s_asyncBiomeBusy = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Start decoding planet ground textures while the surface bake is still loading.</summary>
        public static void PrefetchBiomeLayerTextures(Game_Engine.Core.Biome.BiomeDefinition[]? biomes)
        {
            if (biomes == null) return;
            int n = Math.Min(8, biomes.Length);
            for (int i = 0; i < n; i++)
            {
                RequestBiomeDecode(biomes[i].TopTexturePath ?? "");
                RequestBiomeDecode(biomes[i].UnderTexturePath ?? "");
            }
        }

        static bool BiomeDecodesReady(Game_Engine.Core.Biome.BiomeDefinition[] biomes)
        {
            int n = Math.Min(8, biomes.Length);
            for (int i = 0; i < n; i++)
            {
                string top = biomes[i].TopTexturePath ?? "";
                string under = biomes[i].UnderTexturePath ?? "";
                if (top.Length > 0 && !s_asyncBiomeTex.ContainsKey(top)) return false;
                if (under.Length > 0 && !s_asyncBiomeTex.ContainsKey(under)) return false;
            }
            return true;
        }

        /// <summary>Decode one ground texture off the render thread. The frame only picks up the pixels when they are ready.</summary>
        static void RequestBiomeDecode(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (s_asyncBiomeTex.ContainsKey(path) || !s_asyncBiomeBusy.TryAdd(path, 1))
                return;
            Task.Run(() =>
            {
                Texture2D? tex = null;
                try
                {
                    var abs = ResolveTexturePath(path);
                    if (abs != null)
                    {
                        tex = Texture2D.FromFile(abs);
                        if (tex != null && (tex.Width > BiomeCpuMaxEdge || tex.Height > BiomeCpuMaxEdge))
                            tex = tex.DownscaleMaxEdge(BiomeCpuMaxEdge);
                    }
                }
                catch (Exception ex)
                {
                    Log.Info("[BiomeTex] decode failed: " + ex.Message);
                }
                s_asyncBiomeTex[path] = tex;
            });
        }

        private static Texture2D? TryLoadLayerTexture(string path)
        {
            if (s_layerTextureCache.TryGetValue(path, out var cached))
                return cached;

            Texture2D? tex = null;
            try
            {
                var abs = ResolveTexturePath(path);
                if (abs != null)
                {
                    tex = Texture2D.FromFile(abs);
                    if (tex != null && (tex.Width > BiomeCpuMaxEdge || tex.Height > BiomeCpuMaxEdge))
                        tex = tex.DownscaleMaxEdge(BiomeCpuMaxEdge);
                }
            }
            catch { }

            s_layerTextureCache[path] = tex;
            return tex;
        }

        // ══════════════════════════════════════════════════════════
        //  DEFERRED RENDERING PIPELINE
        // ══════════════════════════════════════════════════════════

        /// <summary>
        /// G-buffer geometry pass: draws opaque standard items to the G-buffer MRT.
        /// Populates thread-static draw item lists for use by RenderForwardOverlays.
        /// The G-buffer FBO must be bound before calling this method.
        /// <paramref name="terrainGBufferShader"/> is asked for the terrain G-buffer program only when a painted
        /// terrain resolves to <see cref="TerrainRenderPath.Deferred"/>; those terrains are then drawn here.
        /// </summary>
        public static void RenderGBufferPass(
            GL gl,
            ShaderProgram gbufferShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            SN.Vector3 sunShineDir,
            bool isES = true,
            Func<ShaderProgram?>? terrainGBufferShader = null,
            bool motionVectors = false)
        {
            AsteroidField.RefreshAll();
            Asteroid.RefreshAll();
            var viewProj = view * proj;
            var planes = s_planes ??= new Plane[6];
            ExtractFrustumPlanes(viewProj, planes);

            var opaqueItems = s_opaqueItems ??= new List<DrawItem>(256);
            var transparentItems = s_transparentItems ??= new List<DrawItem>(64);
            opaqueItems.Clear();
            transparentItems.Clear();

            bool skipPlanetVegInSceneGraph = PlanetVegetationSystem.AnyUseDedicatedRenderPass;
            var prevSkipG = SkipPlanetVegetationDraws;
            SkipPlanetVegetationDraws = skipPlanetVegInSceneGraph || prevSkipG;
            // The deferred scene target (texture color + depth) always takes the projected decal pass.
            s_projectedDecalPass = DecalRenderer.Active?.CanRenderDeferred(gl) == true;
            try
            {
                GatherSceneDrawItems(view, proj, planes, opaqueItems, transparentItems, allowReuse: false);
            }
            finally { s_projectedDecalPass = false; }
            SkipPlanetVegetationDraws = prevSkipG;

            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Less);
            gl.DepthMask(true);
            gl.Disable(EnableCap.Blend);

            var globals = GlobalUniforms.ForContext(gl);
            var windDir = WindSystem.Direction.LengthSquared() > 1e-6f
                ? SN.Vector3.Normalize(WindSystem.Direction)
                : SN.Vector3.UnitX;
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time);
            globals.UpdateLighting(
                SN.Vector3.UnitY, 0f, SN.Vector3.One, 0f,
                lightIsPoint: false, SN.Vector3.Zero, 0f,
                hasShadow: shadowFBO?.DepthTexture != null, in shadowVP,
                windDir: windDir, windTime: WindSystem.Time);

            gbufferShader.Use();

            // Build render context — ForceStandardShader ensures custom shader items
            // render with the G-buffer shader instead of their custom shaders.
            var renderCtx = new RenderContext
            {
                View = view,
                Proj = proj,
                CamPos = camPos,
                LightDir = SN.Vector3.UnitY,
                LightColor = SN.Vector3.One,
                DiffuseK = 0f,
                Ambient = 0f,
                ShadowVP = shadowVP,
                ShadowFBO = shadowFBO,
                SunShineDir = sunShineDir,
                StandardShader = gbufferShader,
                Cache = cache,
                Globals = globals,
                IsES = isES,
                ForceStandardShader = true,
                MotionVectors = motionVectors,
                DrawPass = StandardDrawPass.GBuffer
            };

            bool desktopWireframe = DebugViewMode == RenderDebugMode.Wireframe && !isES;
            if (desktopWireframe)
                gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Line);
            try
            {
                DrawOpaqueItemsWithAutoInstancing(
                    gl, gbufferShader, cache, opaqueItems, in renderCtx,
                    skipTerrainWithLayers: true,
                    skipAllTerrain: false,
                    isGBufferPass: true);
                if (terrainGBufferShader != null)
                    DrawDeferredTerrain(gl, terrainGBufferShader, cache, opaqueItems);
            }
            finally
            {
                if (desktopWireframe)
                    gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Fill);
            }
        }

        /// <summary>
        /// Painted terrain that resolves to <see cref="TerrainRenderPath.Deferred"/> into the bound G-buffer.
        /// <see cref="RenderForwardOverlays"/> skips the same terrains when the shader was available.
        /// </summary>
        static void DrawDeferredTerrain(GL gl, Func<ShaderProgram?> requestShader, ResourceCache cache, List<DrawItem> opaqueItems)
        {
            ShaderProgram? shader = null;
            Terrain? boundTerrain = null;
            GlDebug.Scope dbg = default;
            try
            {
                foreach (var item in opaqueItems)
                {
                    if (item.Terrain == null || item.Terrain.Layers.Count <= 0) continue;
                    if (!TerrainRenderPaths.DrawsDeferred(item.Terrain.RenderPath, deferredAvailable: true)) continue;
                    if (shader == null)
                    {
                        shader = requestShader();
                        if (shader == null) return;
                        dbg = GlDebug.Group(gl, "Terrain G-Buffer");
                        shader.Use();
                        shader.SetFloat("uParallaxStrength", 0.035f);
                        gl.Enable(EnableCap.CullFace);
                        gl.CullFace(TriangleFace.Back);
                    }
                    if (!ReferenceEquals(item.Terrain, boundTerrain))
                    {
                        boundTerrain = item.Terrain;
                        BindTerrainState(gl, shader, cache, boundTerrain);
                    }
                    DrawTerrainChunk(gl, shader, cache, item);
                }
            }
            finally
            {
                dbg.Dispose();
            }
        }

        /// <summary>
        /// Deferred lighting pass: fullscreen quad that reads G-buffer, computes PBR Cook-Torrance
        /// lighting with multi-light support, and outputs the lit scene.
        /// </summary>
        [ThreadStatic] static List<Light>? s_deferredDirScratch, s_deferredLocalScratch;

        public static void RenderDeferredLighting(
            GL gl,
            ShaderProgram deferredShader,
            FullscreenQuad fsQuad,
            GPUFramebuffer gbufferFBO,
            GPUTexture? ssaoTexture,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            in SN.Matrix4x4 shadowVP,
            SN.Vector3 sunShineDir,
            float ambient,
            float shadowBias,
            float ssaoIntensity = 1f,
            TiledLightTextureSystem? tiledLights = null,
            int screenWidth = 0,
            int screenHeight = 0,
            GPUTexture? reflectionProbeCubemap = null,
            float reflectionProbeBlend = 0f,
            CascadedShadowMap? cascadedShadow = null,
            int specOcclusionMode = 0,
            ClusteredLightSystem? clusters = null)
        {
            bool clustered = clusters is { Ready: true };
            if (clustered) tiledLights = null;
            // Update FrameGlobals & LightingGlobals UBOs for deferred lighting pass
            var globals = GlobalUniforms.ForContext(gl);
            bool hasShadow = cascadedShadow != null || shadowFBO?.DepthTexture != null;
            GameRenderPipeline.ExtractNearFar(in proj, out float nearP, out float farP);
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time, screenWidth, screenHeight, nearP, farP);
            globals.UpdateLighting(
                sunShineDir, 1f, SN.Vector3.One, ambient,
                lightIsPoint: false, SN.Vector3.Zero, 0f,
                hasShadow: hasShadow, in shadowVP,
                cascadeCount: hasShadow ? 1 : 0,
                cascadeSplits: new SN.Vector4(1000f, 1000f, 1000f, 1000f));

            deferredShader.Use();
            deferredShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);
            deferredShader.SetInt("uDebugViewMode", (int)DebugViewMode);

            // Texture unit map (0..14 — zero collisions, GLES 3.0 safe):
            // 0..2: G-buffer MRT | 3: gDepth | 4: uSSAOTex | 7..10: CSM shadows | 11..13: Tiled lights | 14: uEnvMap
            if (gbufferFBO.ColorTextures != null && gbufferFBO.ColorTextures.Length >= 3)
            {
                gbufferFBO.ColorTextures[0].Bind(TextureUnit.Texture0);
                deferredShader.SetTexture("gAlbedoMetallic", 0);

                gbufferFBO.ColorTextures[1].Bind(TextureUnit.Texture1);
                deferredShader.SetTexture("gNormalRoughness", 1);

                gbufferFBO.ColorTextures[2].Bind(TextureUnit.Texture2);
                deferredShader.SetTexture("gEmissiveAO", 2);
            }

            // Depth (unit 3)
            if (gbufferFBO.DepthTexture != null)
            {
                gbufferFBO.DepthTexture.Bind(TextureUnit.Texture3);
                deferredShader.SetTexture("gDepth", 3);
            }

            // SSAO (unit 4)
            if (ssaoTexture != null)
            {
                ssaoTexture.Bind(TextureUnit.Texture4);
                deferredShader.SetTexture("uSSAOTex", 4);
                deferredShader.SetInt("uHasSSAO", 1);
                deferredShader.SetFloat("uSSAOIntensity", Math.Clamp(ssaoIntensity, 0f, 2f));
            }
            else
            {
                deferredShader.SetInt("uHasSSAO", 0);
                deferredShader.SetFloat("uSSAOIntensity", 0f);
            }
            deferredShader.SetInt("uSpecOcclusionMode", ssaoTexture != null ? specOcclusionMode : 0);

            // Shadow map(s) (units 7..10)
            if (hasShadow)
            {
                BindShadowMapsToShader(deferredShader, shadowFBO, cascadedShadow, 7);
                deferredShader.SetFloat("uShadowBias", shadowBias);
                deferredShader.SetVector3("uSunDir", sunShineDir);
            }

            // Inverse VP (uCamPos and uAmbient come from FrameGlobals / LightingGlobals UBOs)
            var vp = view * proj;
            SN.Matrix4x4.Invert(vp, out var invVP);
            deferredShader.SetMatrix4("uInvViewProj", invVP);

            SetPlanetPropFill(deferredShader, camPos);

            var dirScratch = s_deferredDirScratch ??= new List<Light>(8);
            var localScratch = s_deferredLocalScratch ??= new List<Light>(128);
            dirScratch.Clear();
            localScratch.Clear();
            if (tiledLights != null && screenWidth > 0 && screenHeight > 0)
                tiledLights.BuildAndUpload(screenWidth, screenHeight, in view, in proj, dirScratch, localScratch);
            else
            {
                foreach (var light in Light.AllLights)
                {
                    if (light is not { IsActiveAndEnabled: true, gameObject: not null }) continue;
                    if (light.Type == LightType.Directional)
                    {
                        if (dirScratch.Count < TiledLightTextureSystem.MaxDirLights)
                            dirScratch.Add(light);
                    }
                    else if (localScratch.Count < TiledLightTextureSystem.MaxLocalLights)
                        localScratch.Add(light);
                }
            }

            int dirCount = Math.Min(dirScratch.Count, TiledLightTextureSystem.MaxDirLights);
            deferredShader.SetInt("uDirLightCount", dirCount);
            for (int i = 0; i < TiledLightTextureSystem.MaxDirLights; i++)
            {
                if (i < dirCount)
                {
                    var light = dirScratch[i];
                    var d = light.GetWorldDirection();
                    deferredShader.SetVector3(UniformNames.At("uDirLightDirs", i), SN.Vector3.Normalize(-d));
                    deferredShader.SetVector3(UniformNames.At("uDirLightColors", i),
                        ProjectQualitySettings.ColorToShader(light.GetFilteredColor01()));
                    deferredShader.SetFloat(UniformNames.At("uDirLightIntensities", i), light.GetShaderIntensity());
                }
                else
                {
                    deferredShader.SetVector3(UniformNames.At("uDirLightDirs", i), SN.Vector3.UnitY);
                    deferredShader.SetVector3(UniformNames.At("uDirLightColors", i), SN.Vector3.Zero);
                    deferredShader.SetFloat(UniformNames.At("uDirLightIntensities", i), 0f);
                }
            }

            // Tiled local lights (units 11, 12, 13)
            int localCount = localScratch.Count;
            if (tiledLights != null && screenWidth > 0 && screenHeight > 0)
            {
                deferredShader.SetInt("uLocalLightCount", localCount);
                deferredShader.SetInt("uTilesX", tiledLights.TilesX);
                deferredShader.SetInt("uTilesY", tiledLights.TilesY);
                if (localCount > 0)
                    tiledLights.BindToShader(deferredShader, 11);
            }
            else
            {
                deferredShader.SetInt("uLocalLightCount", 0);
                deferredShader.SetInt("uTilesX", 1);
                deferredShader.SetInt("uTilesY", 1);
            }
            deferredShader.SetInt("uClusteredLights", clustered ? 1 : 0);
            if (clustered)
                clusters!.Bind(deferredShader, 11, screenWidth, screenHeight);

            // ReflectionProbe specular IBL (unit 14)
            BindEnvMapToShader(gl, deferredShader, camPos, 14, reflectionProbeCubemap, reflectionProbeBlend, secondUnit: 6);

            // Point/spot shadow atlas (unit 5)
            LocalShadowAtlas.BindActive(gl, deferredShader, 5);

            // Interior / cave 3D light probe volume (unit 15 — always bound with 1x1x1 fallback)
            LightProbeVolume.BindToDeferredShader(gl, deferredShader, camPos, 15);

            // Draw fullscreen quad — do not write depth here; scene FBO depth is filled by the
            // gbuffer→scene blit in GameView so forward overlays (terrain) depth-test correctly.
            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.Blend);
            gl.DepthMask(false);
            fsQuad.Draw();
            gl.DepthMask(true);
            gl.Enable(EnableCap.DepthTest);
        }

        /// <summary>
        /// Fills the current framebuffer's depth buffer from a depth texture (fullscreen pass).
        /// Color writes are masked off; call with the scene FBO bound after deferred lighting.
        /// </summary>
        public static void RenderDepthTextureToFramebufferDepth(
            GL gl,
            ShaderProgram depthCopyShader,
            FullscreenQuad fsQuad,
            GPUTexture gbufferDepth)
        {
            // Sample depth as a float (same as deferred). Shadow maps use compare mode; gbuffer depth must not.
            const TextureParameterName TextureCompareMode = (TextureParameterName)0x884C;
            gl.ColorMask(false, false, false, false);
            gl.DepthMask(true);
            // GL skips depth writes altogether when the depth test is disabled.
            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Always);
            gl.Disable(EnableCap.CullFace);
            gl.Disable(EnableCap.StencilTest);
            depthCopyShader.Use();
            gbufferDepth.Bind(TextureUnit.Texture0);
            gl.TexParameter(TextureTarget.Texture2D, TextureCompareMode, 0);
            depthCopyShader.SetTexture("uDepth", 0);
            fsQuad.Draw();
            gl.ColorMask(true, true, true, true);
            gl.Enable(EnableCap.CullFace);
            gl.DepthFunc(DepthFunction.Less);
        }

        /// <summary>
        /// Forward overlay pass: renders terrain, custom shader items, and transparent objects.
        /// Re-gathers draw items for this view/proj (do not rely on lists left from RenderGBufferPass alone).
        /// </summary>
        public static void RenderForwardOverlays(
            GL gl,
            ShaderProgram standardShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            float diffuseK,
            float ambient,
            bool lightIsPoint,
            SN.Vector3 lightPosW,
            float lightRange,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            SN.Vector3 sunShineDir,
            ShaderProgram? terrainShader = null,
            bool isES = true,
            SN.Vector3 lightColor = default,
            CascadedShadowMap? cascadedShadow = null,
            Action? drawWorldBeforeTransparency = null,
            bool terrainGBufferAvailable = false)
        {
            AsteroidField.RefreshAll();
            Asteroid.RefreshAll();
            var viewProj = view * proj;
            var planes = s_planes ??= new Plane[6];
            ExtractFrustumPlanes(viewProj, planes);

            var opaqueItems = s_opaqueItems ??= new List<DrawItem>(256);
            var transparentItems = s_transparentItems ??= new List<DrawItem>(64);
            opaqueItems.Clear();
            transparentItems.Clear();
            bool skipPlanetVegInSceneGraph = PlanetVegetationSystem.AnyUseDedicatedRenderPass;
            var prevSkipF = SkipPlanetVegetationDraws;
            SkipPlanetVegetationDraws = skipPlanetVegInSceneGraph || prevSkipF;
            bool projectedDecals = DecalRenderer.CanRenderInto(gl);
            s_projectedDecalPass = projectedDecals;
            try
            {
                GatherSceneDrawItems(view, proj, planes, opaqueItems, transparentItems, allowReuse: true);
            }
            finally { s_projectedDecalPass = false; }
            SkipPlanetVegetationDraws = prevSkipF;

            var globals = GlobalUniforms.ForContext(gl);
            var resolvedLightColor = lightColor == default ? new SN.Vector3(1f, 1f, 1f) : lightColor;
            bool hasShadow = cascadedShadow != null || shadowFBO?.DepthTexture != null;
            var windDir = WindSystem.Direction.LengthSquared() > 1e-6f
                ? SN.Vector3.Normalize(WindSystem.Direction)
                : SN.Vector3.UnitX;

            GameRenderPipeline.ExtractNearFar(in proj, out float nearP, out float farP);
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time, nearPlane: nearP, farPlane: farP);
            globals.UpdateLighting(
                lightDir, diffuseK, resolvedLightColor, ambient,
                lightIsPoint, lightPosW, lightRange,
                hasShadow, in shadowVP,
                cascadeCount: hasShadow ? 1 : 0,
                cascadeSplits: new SN.Vector4(1000f, 1000f, 1000f, 1000f),
                windDir: windDir,
                windTime: WindSystem.Time);
            BindNearestPointLights(globals, camPos, lightIsPoint ? lightPosW : null);
            BeginForwardLights(gl, standardShader, lightIsPoint ? lightPosW : null);

            var renderCtx = new RenderContext
            {
                View = view,
                Proj = proj,
                CamPos = camPos,
                LightDir = lightDir,
                LightColor = resolvedLightColor,
                DiffuseK = diffuseK,
                Ambient = ambient,
                ShadowVP = shadowVP,
                ShadowFBO = shadowFBO,
                CascadedShadow = cascadedShadow,
                SunShineDir = sunShineDir,
                StandardShader = standardShader,
                Cache = cache,
                Globals = globals,
                IsES = isES,
                ForwardLights = true
            };

            // --- TERRAIN PASS ---
            if (terrainShader != null)
            {
                Terrain? boundTerrain = null;
                gl.Disable(EnableCap.StencilTest);
                gl.ColorMask(true, true, true, true);
                gl.DepthMask(true);
                gl.Enable(EnableCap.DepthTest);
                // Deferred-only: scene depth was copied from the G-buffer (terrain was never drawn there).
                // LEQUAL + slight polygon offset tolerates quantization / copy vs rasterization mismatch; strict
                // Less can reject every terrain fragment if stored depth is even one ULP closer than drawn depth.
                gl.DepthFunc(DepthFunction.Lequal);
                gl.Enable(EnableCap.PolygonOffsetFill);
                gl.PolygonOffset(-1f, -1f);
                terrainShader.Use();
                terrainShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);
                terrainShader.SetFloat("uParallaxStrength", 0.035f);
                terrainShader.SetFloat("uShadowBias", 0.008f);
                terrainShader.SetVector3("uSunDir", sunShineDir);
                BindShadowMapsToShader(
                    terrainShader,
                    hasShadow ? shadowFBO : null,
                    hasShadow ? cascadedShadow : null,
                    7,
                    cache);
                EnvironmentLighting.BindAmbient(gl, terrainShader, camPos);

                gl.Enable(EnableCap.CullFace);
                gl.CullFace(TriangleFace.Back);

                foreach (var item in opaqueItems)
                {
                    if (item.Terrain == null || item.Terrain.Layers.Count <= 0) continue;
                    // Already in the G-buffer (RenderGBufferPass) and lit by the deferred pass.
                    if (TerrainRenderPaths.DrawsDeferred(item.Terrain.RenderPath, terrainGBufferAvailable)) continue;
                    if (!ReferenceEquals(item.Terrain, boundTerrain))
                    {
                        boundTerrain = item.Terrain;
                        BindTerrainState(gl, terrainShader, cache, boundTerrain);
                    }
                    DrawTerrainChunk(gl, terrainShader, cache, item);
                }
                gl.Disable(EnableCap.PolygonOffsetFill);
                gl.PolygonOffset(0f, 0f);
            }

            // CUSTOM SHADER FORWARD PASS — re-render items that have custom shaders
            // with their actual shaders. They were already written to the G-buffer (for
            // depth, SSAO, etc.) with the standard PBR shader, so we use GL_LEQUAL depth
            // to overdraw only where they already exist.
            {
                var customCtx = new RenderContext
                {
                    View = view,
                    Proj = proj,
                    CamPos = camPos,
                    LightDir = lightDir,
                    LightColor = resolvedLightColor,
                    DiffuseK = diffuseK,
                    Ambient = ambient,
                    ShadowVP = shadowVP,
                    ShadowFBO = shadowFBO,
                    CascadedShadow = cascadedShadow,
                    SunShineDir = sunShineDir,
                    StandardShader = standardShader,
                    Cache = cache,
                    Globals = globals,
                    IsES = isES,
                    ForceStandardShader = false,
                    ForwardLights = true
                };

                gl.DepthFunc(DepthFunction.Lequal);
                foreach (var item in opaqueItems)
                {
                    if (item.Terrain != null) continue;
                    var mat = item.Mat;
                    if (mat == null || string.IsNullOrWhiteSpace(mat.ShaderAssetPath)) continue;

                    // Opaque lit Surface shaders were already rendered natively into the G-Buffer
                    // (avoid double-drawing / double-tonemapping).
                    if (IsDeferredSurfaceShader(mat, out _, out _)) continue;

                    DrawMeshItem(gl, standardShader, cache, item, in customCtx);
                }
                gl.DepthFunc(DepthFunction.Less);
            }

            DrawWorldBeforeTransparency(globals, drawWorldBeforeTransparency);
            bool decalsInGBuffer = DecalGBufferPass.ConsumeRendered();
            if (projectedDecals && !decalsInGBuffer) DecalRenderer.Active?.Render(cache);
            DrawTransparentItems(gl, transparentItems, in renderCtx);
            EndForwardLights(standardShader);
        }

        /// <summary>
        /// SSAO pass: computes screen-space ambient occlusion from G-buffer depth + normals.
        /// The SSAO FBO must be bound before calling.
        /// </summary>
        public static void RenderSSAO(
            GL gl,
            ShaderProgram ssaoShader,
            FullscreenQuad fsQuad,
            GPUFramebuffer gbufferFBO,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            int screenWidth,
            int screenHeight,
            float radius = 0.5f,
            float bias = 0.025f,
            int sampleCount = 24)
        {
            ssaoShader.Use();

            // Bind G-buffer textures
            if (gbufferFBO.ColorTextures != null && gbufferFBO.ColorTextures.Length >= 2)
            {
                gbufferFBO.ColorTextures[1].Bind(TextureUnit.Texture0);
                ssaoShader.SetTexture("gNormalRoughness", 0);
            }
            if (gbufferFBO.DepthTexture != null)
            {
                gbufferFBO.DepthTexture.Bind(TextureUnit.Texture1);
                ssaoShader.SetTexture("gDepth", 1);
            }

            ssaoShader.SetMatrix4("uProjection", proj);
            ssaoShader.SetMatrix4("uView", view);
            var vp = view * proj;
            SN.Matrix4x4.Invert(vp, out var invVP);
            ssaoShader.SetMatrix4("uInvViewProj", invVP);

            ssaoShader.SetFloat("uRadius", radius);
            ssaoShader.SetFloat("uBias", bias);
            ssaoShader.SetInt("uSampleCount", Math.Clamp(sampleCount, 4, 32));
            ssaoShader.SetVector2("uNoiseScale", screenWidth / 4f, screenHeight / 4f);

            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.CullFace);
            fsQuad.Draw();
            gl.Enable(EnableCap.CullFace);
            gl.Enable(EnableCap.DepthTest);
        }

        /// <summary>SSAO bilateral blur pass. The blur FBO must be bound before calling.</summary>
        public static void RenderSSAOBlur(
            GL gl,
            ShaderProgram blurShader,
            FullscreenQuad fsQuad,
            GPUTexture ssaoInput,
            GPUFramebuffer gbufferFBO,
            int width,
            int height,
            float depthSigma = 80f)
        {
            blurShader.Use();
            ssaoInput.Bind(TextureUnit.Texture0);
            blurShader.SetTexture("uSSAOInput", 0);
            if (gbufferFBO.DepthTexture != null)
            {
                gbufferFBO.DepthTexture.Bind(TextureUnit.Texture1);
                blurShader.SetTexture("gDepth", 1);
            }
            blurShader.SetVector2("uTexelSize", 1f / width, 1f / height);
            blurShader.SetFloat("uDepthSigma", depthSigma);

            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.CullFace);
            fsQuad.Draw();
            gl.Enable(EnableCap.CullFace);
            gl.Enable(EnableCap.DepthTest);
        }

        /// <summary>
        /// SSR pass: screen-space reflections from the lit scene + G-buffer.
        /// The output FBO must be bound before calling.
        /// </summary>
        public static void RenderSSR(
            GL gl,
            ShaderProgram ssrShader,
            FullscreenQuad fsQuad,
            GPUTexture litScene,
            GPUFramebuffer gbufferFBO,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            int screenWidth,
            int screenHeight,
            int maxRaySteps = 64,
            float roughnessCutoff = 0.6f,
            float maxRayLength = 50f)
        {
            ssrShader.Use();

            litScene.Bind(TextureUnit.Texture0);
            ssrShader.SetTexture("uLitScene", 0);

            if (gbufferFBO.ColorTextures != null && gbufferFBO.ColorTextures.Length >= 2)
            {
                gbufferFBO.ColorTextures[1].Bind(TextureUnit.Texture1);
                ssrShader.SetTexture("gNormalRoughness", 1);

                gbufferFBO.ColorTextures[0].Bind(TextureUnit.Texture2);
                ssrShader.SetTexture("gAlbedoMetallic", 2);
            }
            if (gbufferFBO.DepthTexture != null)
            {
                gbufferFBO.DepthTexture.Bind(TextureUnit.Texture3);
                ssrShader.SetTexture("gDepth", 3);
            }

            ssrShader.SetMatrix4("uView", view);
            ssrShader.SetMatrix4("uProjection", proj);
            var vp = view * proj;
            SN.Matrix4x4.Invert(vp, out var invVP);
            ssrShader.SetMatrix4("uInvViewProj", invVP);
            ssrShader.SetVector3("uCamPos", camPos);
            ssrShader.SetVector2("uScreenSize", screenWidth, screenHeight);
            ssrShader.SetInt("uMaxSteps", Math.Clamp(maxRaySteps, 4, 128));
            ssrShader.SetFloat("uRoughnessCutoff", roughnessCutoff);
            ssrShader.SetInt("uAlbedoSrgb", ProjectQualitySettings.LinearActive ? 1 : 0);
            ssrShader.SetFloat("uMaxRayLength", Math.Max(1f, maxRayLength));

            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.CullFace);
            fsQuad.Draw();
            gl.Enable(EnableCap.CullFace);
            gl.Enable(EnableCap.DepthTest);
        }

        public static void RenderTemporalAA(
            GL gl,
            ShaderProgram taaShader,
            FullscreenQuad fsQuad,
            GPUTexture currScene,
            GPUTexture? history,
            GPUTexture depthTexture,
            in SN.Matrix4x4 invViewProj,
            in SN.Matrix4x4 prevViewProj,
            int width,
            int height,
            float blendNew,
            float sharpen,
            bool resetHistory)
        {
            taaShader.Use();
            currScene.Bind(TextureUnit.Texture0);
            taaShader.SetTexture("uCurr", 0);
            var histTex = history ?? currScene;
            histTex.Bind(TextureUnit.Texture1);
            taaShader.SetTexture("uHistory", 1);
            depthTexture.Bind(TextureUnit.Texture2);
            taaShader.SetTexture("uDepth", 2);
            taaShader.SetMatrix4("uInvViewProj", invViewProj);
            taaShader.SetMatrix4("uPrevViewProj", prevViewProj);
            taaShader.SetVector2("uTexel", 1f / width, 1f / height);
            taaShader.SetFloat("uAlpha", resetHistory ? 1f : Math.Clamp(blendNew, 0.02f, 0.5f));
            taaShader.SetFloat("uSharpen", Math.Clamp(sharpen, 0f, 1f));

            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.CullFace);
            fsQuad.Draw();
            gl.Enable(EnableCap.CullFace);
            gl.Enable(EnableCap.DepthTest);
        }

        /// <summary>
        /// Volumetric fog pass: ray-marched fullscreen effect that reads the scene
        /// color + depth and composites fog with light scattering and shadow occlusion.
        /// The output FBO must be bound before calling.
        /// </summary>
        public static void RenderVolumetricFog(
            GL gl,
            ShaderProgram volFogShader,
            FullscreenQuad fsQuad,
            GPUTexture sceneColor,
            GPUTexture sceneDepth,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            SN.Vector3 lightColor,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            PostProcessVolume volume,
            float time)
            => RenderVolumetricFog(gl, volFogShader, fsQuad, sceneColor, sceneDepth,
                in view, in proj, camPos, lightDir, lightColor, shadowFBO, in shadowVP,
                PostProcessSettings.FromVolume(volume), time, stabilizeJitter: false);

        public static void RenderVolumetricFog(
            GL gl,
            ShaderProgram volFogShader,
            FullscreenQuad fsQuad,
            GPUTexture sceneColor,
            GPUTexture sceneDepth,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            SN.Vector3 lightColor,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            PostProcessSettings settings,
            float time,
            CascadedShadowMap? cascades = null,
            bool stabilizeJitter = false)
        {
            volFogShader.Use();

            sceneColor.Bind(TextureUnit.Texture0);
            volFogShader.SetTexture("uSceneColor", 0);

            sceneDepth.Bind(TextureUnit.Texture1);
            volFogShader.SetTexture("gDepth", 1);

            var vp = view * proj;
            SN.Matrix4x4.Invert(vp, out var invVP);
            volFogShader.SetMatrix4("uInvViewProj", invVP);
            volFogShader.SetVector3("uCamPos", camPos);
            volFogShader.SetVector3("uLightDir", lightDir);
            bool linear = ProjectQualitySettings.LinearActive;
            volFogShader.SetVector3("uLightColor", ProjectQualitySettings.ColorToShader(lightColor, linear));

            bool globalFogOn = settings.VolumetricFogEnabled;
            volFogShader.SetFloat("uFogDensity", globalFogOn ? settings.VolumetricFogDensity : 0f);
            volFogShader.SetFloat("uFogAnisotropy", settings.VolumetricFogAnisotropy);
            volFogShader.SetFloat("uFogScattering", settings.VolumetricFogScattering);
            volFogShader.SetFloat("uFogHeightFalloff", settings.VolumetricFogHeightFalloff);
            volFogShader.SetFloat("uFogBaseHeight", settings.VolumetricFogBaseHeight);
            volFogShader.SetFloat("uFogNoiseScale", settings.VolumetricFogNoiseScale);
            volFogShader.SetFloat("uFogNoiseSpeed", settings.VolumetricFogNoiseSpeed);
            float maxFogDist = globalFogOn ? settings.VolumetricFogMaxDistance : MathF.Max(settings.VolumetricFogMaxDistance, 160f);
            volFogShader.SetFloat("uFogMaxDistance", maxFogDist);
            volFogShader.SetVector3("uFogColor", ProjectQualitySettings.ColorToShader(settings.VolumetricFogColor, linear));
            int fogSteps = Math.Clamp(settings.VolumetricFogSteps, 4, 64);
            volFogShader.SetInt("uFogSteps", fogSteps);
            volFogShader.SetFloat("uTime", time);

            // Spherical planet radial height for volumetric fog (nearest active planet within 2.5x radius).
            SN.Vector3 fogPlanetCenter = SN.Vector3.Zero;
            float fogPlanetRadius = 0f;
            float bestPlanetDist = float.PositiveInfinity;
            var activePlanets = PlanetTerrain.ActivePlanets;
            for (int pi = 0; pi < activePlanets.Count; pi++)
            {
                var p = activePlanets[pi];
                if (p == null || !p.IsActiveAndEnabled) continue;
                var pc = p.GetWorldCenter();
                float pr = MathF.Max(1f, (p.Config?.Radius ?? p.Radius) * p.GetWorldRadiusScale());
                float d = SN.Vector3.Distance(camPos, pc);
                if (d < pr * 2.5f && d < bestPlanetDist)
                {
                    bestPlanetDist = d;
                    fogPlanetCenter = pc;
                    fogPlanetRadius = pr;
                }
            }
            volFogShader.SetVector3("uFogPlanetCenter", fogPlanetCenter);
            volFogShader.SetFloat("uFogPlanetRadius", fogPlanetRadius);

            // Localized FogVolume regions (caves, interiors, mist pockets)
            Span<PackedFogVolume> packedVols = stackalloc PackedFogVolume[FogVolume.MaxShaderVolumes];
            int volCount = FogVolume.PackNearest(camPos, linear, packedVols);
            volFogShader.SetInt("uFogVolumeCount", volCount);
            if (volCount > 0)
            {
                var mats = s_fogVolMats ??= new SN.Matrix4x4[FogVolume.MaxShaderVolumes];
                var cols = s_fogVolCols ??= new SN.Vector4[FogVolume.MaxShaderVolumes];
                var prms = s_fogVolParams ??= new SN.Vector4[FogVolume.MaxShaderVolumes];
                for (int vi = 0; vi < volCount; vi++)
                {
                    mats[vi] = packedVols[vi].WorldToUnit;
                    cols[vi] = packedVols[vi].ColorDensity;
                    prms[vi] = packedVols[vi].Params;
                }
                volFogShader.SetMatrix4Array("uFogVolInvWorld", mats.AsSpan(0, volCount));
                volFogShader.SetVector4Array("uFogVolColorDensity", cols.AsSpan(0, volCount));
                volFogShader.SetVector4Array("uFogVolParams", prms.AsSpan(0, volCount));
            }
            // Animated IGN hides banding without TAA. With TAA the offset must stay put or fog flickers
            // across the whole frame as history rejects the changing dither.
            if (stabilizeJitter)
                volFogShader.SetVector2("uJitterOffset", 0f, 0f);
            else
            {
                float t = MathF.Abs(time * 7f);
                volFogShader.SetVector2("uJitterOffset", (t - MathF.Floor(t)) * 64f, (t * 0.37f - MathF.Floor(t * 0.37f)) * 64f);
            }

            // Unit 6: clustered lights for local in-scattering (off = the legacy sun-only fog).
            var clusters = ClusteredLightSystem.Active;
            int fogLocalLights = FogLocalLights.LightsPerSample(ProjectQualitySettings.Current, clusters is { Ready: true });
            volFogShader.SetInt("uFogLocalLights", fogLocalLights);
            if (fogLocalLights > 0)
            {
                clusters!.Bind(volFogShader, 6);
                volFogShader.SetInt("uFogLocalStride", FogLocalLights.Stride(fogSteps));
                volFogShader.SetVector3("uCamForward", SN.Vector3.Normalize(new SN.Vector3(-view.M13, -view.M23, -view.M33)));
            }

            // Units 2..5: shadow cascades. Unused samplers point at unit 2 so every sampler has a valid 2D texture.
            var fogVps = s_volFogShadowVps ??= new SN.Matrix4x4[4];
            int shadowCount = 0;
            if (cascades != null && cascades.CascadeCount > 0)
            {
                for (int i = 0; i < cascades.CascadeCount && i < 4; i++)
                {
                    var depth = cascades.Cascades[i].FBO.DepthTexture;
                    if (depth == null) break;
                    depth.Bind(TextureUnit.Texture2 + i);
                    fogVps[i] = cascades.LightVPs[i];
                    shadowCount++;
                }
            }
            else if (shadowFBO?.DepthTexture != null)
            {
                shadowFBO.DepthTexture.Bind(TextureUnit.Texture2);
                fogVps[0] = shadowVP;
                shadowCount = 1;
            }
            if (shadowCount == 0)
                ShadowSampling.BindFallback(gl, 2);
            volFogShader.SetTexture("uShadowMap", 2);
            volFogShader.SetTexture("uShadowMap1", shadowCount > 1 ? 3 : 2);
            volFogShader.SetTexture("uShadowMap2", shadowCount > 2 ? 4 : 2);
            volFogShader.SetTexture("uShadowMap3", shadowCount > 3 ? 5 : 2);
            volFogShader.SetInt("uShadowCount", shadowCount);
            if (shadowCount > 0)
                volFogShader.SetMatrix4Array("uShadowVPs", fogVps.AsSpan(0, shadowCount));

            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.Blend);
            gl.Disable(EnableCap.CullFace);
            gl.ColorMask(true, true, true, true);
            fsQuad.Draw();
            gl.Enable(EnableCap.CullFace);
            gl.Enable(EnableCap.DepthTest);
        }

        // ══════════════════════════════════════════════════════════

        [ThreadStatic] private static SN.Matrix4x4[]? s_volFogShadowVps;
        [ThreadStatic] private static SN.Matrix4x4[]? s_fogVolMats;
        [ThreadStatic] private static SN.Vector4[]? s_fogVolCols;
        [ThreadStatic] private static SN.Vector4[]? s_fogVolParams;
        [ThreadStatic] private static SN.Vector4[]? s_planetFwdPosRange;
        [ThreadStatic] private static SN.Vector4[]? s_planetFwdColor;
        [ThreadStatic] private static SN.Vector4[]? s_planetFwdDirType;
        [ThreadStatic] private static SN.Vector4[]? s_planetFwdCone;

        // Reusable scratch buffers for zero-allocation nearest point-light gathering
        [ThreadStatic] private static Light?[]? s_nearestPointSlots;
        [ThreadStatic] private static float[]? s_nearestPointDists;

        // ---------- Forward per-object point/spot lights ----------
        [ThreadStatic] static LocalLightInfo[]? s_fwdLights;
        [ThreadStatic] static int s_fwdLightCount;
        [ThreadStatic] static SN.Vector4[]? s_fwdPosRange, s_fwdColor, s_fwdDirType, s_fwdCone;

        /// <summary>Collect this frame's point/spot lights (and their local shadow tiles) for <see cref="ApplyForwardLights"/>.</summary>
        static void GatherForwardLights(GL gl, SN.Vector3? excludePointPos)
        {
            var arr = s_fwdLights ??= new LocalLightInfo[64];
            int n = 0;
            var lights = Light.AllLights;
            for (int i = 0; i < lights.Count; i++)
            {
                var light = lights[i];
                if (light is not { IsActiveAndEnabled: true, gameObject: not null } || light.Type == LightType.Directional) continue;
                if (light.Intensity <= 0.01f || light.Range <= 0.05f) continue;
                var p = light.GetWorldPosition();
                // The primary point light is already applied through uLightIsPoint.
                if (light.Type == LightType.Point && excludePointPos is { } ex && SN.Vector3.DistanceSquared(p, ex) < 1e-4f)
                    continue;
                if (n == arr.Length)
                {
                    Array.Resize(ref arr, n * 2);
                    s_fwdLights = arr;
                }
                bool spot = light.Type == LightType.Spot;
                var dir = spot ? light.GetWorldDirection() : -SN.Vector3.UnitY;
                arr[n++] = new LocalLightInfo
                {
                    Position = p,
                    Range = light.Range,
                    Color = ProjectQualitySettings.ColorToShader(light.GetFilteredColor01()),
                    Intensity = light.GetShaderIntensity(),
                    Falloff = light.GetFalloffMode(ProjectQualitySettings.LinearActive),
                    Direction = dir.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(dir) : -SN.Vector3.UnitZ,
                    IsSpot = spot,
                    CosInner = MathF.Cos(Math.Clamp(light.InnerAngle, 0.5f, 89f) * MathF.PI / 180f),
                    CosOuter = MathF.Cos(Math.Clamp(light.OuterAngle, 1f, 90f) * MathF.PI / 180f),
                    ShadowSlot = LocalShadowAtlas.ActiveSlotFor(gl, light),
                };
            }
            s_fwdLightCount = n;
        }

        static void WorldSphere(Mesh mesh, in SN.Matrix4x4 world, out SN.Vector3 center, out float radius)
        {
            var s = GetMeshSphere(mesh);
            center = SN.Vector3.Transform(s.Center, world);
            float sx = new SN.Vector3(world.M11, world.M12, world.M13).Length();
            float sy = new SN.Vector3(world.M21, world.M22, world.M23).Length();
            float sz = new SN.Vector3(world.M31, world.M32, world.M33).Length();
            radius = s.Radius * Math.Max(sx, Math.Max(sy, sz));
        }

        /// <summary>Upload the strongest lights for a draw whose world bounds are (<paramref name="center"/>, <paramref name="radius"/>).</summary>
        static void ApplyForwardLights(ShaderProgram shader, SN.Vector3 center, float radius)
        {
            if (ClusteredLightSystem.Active is { Ready: true } clusters)
            {
                shader.SetInt("uFwdLightMode", 2);
                clusters.BindTexture(ForwardClusterUnit);
                return;
            }
            shader.SetInt("uFwdLightMode", 1);
            var lights = s_fwdLights;
            int n = s_fwdLightCount;
            if (lights == null || n == 0)
            {
                shader.SetInt("uFwdLightCount", 0);
                return;
            }
            const int Max = ForwardLightSelector.MaxPerObject;
            Span<int> pick = stackalloc int[Max];
            Span<float> weights = stackalloc float[Max];
            int limit = ProjectQualitySettings.Current.EffectiveLightsPerObject(Max);
            int c = ForwardLightSelector.Select(lights.AsSpan(0, n), center, radius, pick[..limit], weights[..limit]);
            shader.SetInt("uFwdLightCount", c);
            if (c == 0) return;

            var pr = s_fwdPosRange ??= new SN.Vector4[Max];
            var col = s_fwdColor ??= new SN.Vector4[Max];
            var dt = s_fwdDirType ??= new SN.Vector4[Max];
            var cone = s_fwdCone ??= new SN.Vector4[Max];
            for (int i = 0; i < c; i++)
            {
                ref readonly var l = ref lights[pick[i]];
                pr[i] = new SN.Vector4(l.Position, l.Range);
                col[i] = new SN.Vector4(l.Color, l.Intensity);
                dt[i] = new SN.Vector4(l.Direction, l.IsSpot ? 1f : 0f);
                cone[i] = new SN.Vector4(l.CosInner, l.CosOuter, l.ShadowSlot, l.Falloff);
            }
            shader.SetVector4Array("uFwdLightPosRange", pr.AsSpan(0, c));
            shader.SetVector4Array("uFwdLightColor", col.AsSpan(0, c));
            shader.SetVector4Array("uFwdLightDirType", dt.AsSpan(0, c));
            shader.SetVector4Array("uFwdLightCone", cone.AsSpan(0, c));
        }

        /// <summary>Forward-pass setup: gather lights and bind the local shadow atlas (unit 13) on the standard shader.</summary>
        static void BeginForwardLights(GL gl, ShaderProgram standardShader, SN.Vector3? excludePointPos)
        {
            GatherForwardLights(gl, excludePointPos);
            standardShader.Use();
            LocalShadowAtlas.BindActive(gl, standardShader, 13);
            if (ClusteredLightSystem.Active is { Ready: true } clusters)
                clusters.Bind(standardShader, ForwardClusterUnit);
        }

        /// <summary>Texture unit of the clustered light texture in Standard.frag (units 0-14 are taken).</summary>
        const int ForwardClusterUnit = 15;

        /// <summary>Other users of the standard program (previews, planet foliage) keep the legacy UBO point lights.</summary>
        static void EndForwardLights(ShaderProgram standardShader)
        {
            standardShader.Use();
            standardShader.SetInt("uFwdLightMode", 0);
        }

        static void BindNearestPointLights(GlobalUniforms globals, SN.Vector3 camPos, SN.Vector3? excludePointPos = null)
        {
            const int Max = 4;
            var slot = s_nearestPointSlots ??= new Light?[Max];
            var dist = s_nearestPointDists ??= new float[Max];
            for (int i = 0; i < Max; i++)
            {
                slot[i] = null;
                dist[i] = float.MaxValue;
            }

            var lights = Light.AllLights;
            for (int i = 0; i < lights.Count; i++)
            {
                var light = lights[i];
                if (light is not { IsActiveAndEnabled: true, gameObject: not null }) continue;
                if (light.Type != LightType.Point || light.Intensity <= 0.01f || light.Range <= 0.05f)
                    continue;
                var lightPos = light.GetWorldPosition();
                // Primary point light is already applied via uLightIsPoint — skip so Scene View
                // doesn't double the same radiance (deferred applies each local light once).
                if (excludePointPos is { } ex && SN.Vector3.DistanceSquared(lightPos, ex) < 1e-4f)
                    continue;
                float d2 = SN.Vector3.DistanceSquared(lightPos, camPos);
                float reach = light.Range + 6f;
                if (d2 > reach * reach) continue;
                for (int s = 0; s < Max; s++)
                {
                    if (d2 >= dist[s]) continue;
                    for (int k = Max - 1; k > s; k--)
                    {
                        slot[k] = slot[k - 1];
                        dist[k] = dist[k - 1];
                    }
                    slot[s] = light;
                    dist[s] = d2;
                    break;
                }
            }

            static void PackPoint(Light? light, out SN.Vector4 posRange, out SN.Vector4 color)
            {
                if (light == null)
                {
                    posRange = SN.Vector4.Zero;
                    color = SN.Vector4.Zero;
                    return;
                }
                var p = light.GetWorldPosition();
                posRange = new SN.Vector4(p.X, p.Y, p.Z, light.Range);
                // Match deferred local lights: rgb = chromaticity, a = Intensity
                // (shaders multiply rgb * a; do not pre-bake Intensity into rgb).
                color = new SN.Vector4(light.GetFilteredColor01(), light.GetShaderIntensity());
            }

            int count = 0;
            for (int i = 0; i < Max; i++)
                if (slot[i] != null) count = i + 1;

            PackPoint(slot[0], out var pr0, out var c0);
            PackPoint(slot[1], out var pr1, out var c1);
            PackPoint(slot[2], out var pr2, out var c2);
            PackPoint(slot[3], out var pr3, out var c3);

            // Clear references so Light instances aren't retained across scene unloads
            for (int i = 0; i < Max; i++)
                slot[i] = null;

            globals.UpdatePointLights(count, pr0, c0, pr1, c1, pr2, c2, pr3, c3);
        }

        private static void RenderShadowNode(
            GL gl,
            ShaderProgram depthShader,
            ResourceCache cache,
            GameObject go,
            in SN.Matrix4x4 parentWorld,
            in SN.Matrix4x4 lightVP,
            Plane[] planes)
        {
            if (!go.Enabled) return;

            // Planet chunks are rendered by the planet pipeline, not the standard shadow pass.
            if (go.Name != null && (go.Name.StartsWith("PlanetChunk_") || go.Name == "PlanetWater"))
                return;

            if (PlanetVegetationSystem.AnyUseDedicatedRenderPass && IsPlanetVegetationDrawName(go.Name))
                return;

            // Fast skip for culled vegetation chunks
            if (go.Name.StartsWith("chunk_"))
            {
                var bh = go.Behaviors;
                for (int k = 0; k < bh.Count; k++)
                    if (bh[k] is MeshRenderer cmr) { if (!cmr.Enabled) return; break; }
            }

            var world = TransformUtil.WorldFromTransform(go.Transform) * parentWorld;

            Terrain? shadowTerrain = null;
            foreach (var b in go.Behaviors.Each())
            {
                if (shadowTerrain == null && b is Terrain st && st.Enabled) shadowTerrain = st;
            }
            if (shadowTerrain == null && go.Parent != null)
            {
                foreach (var b in go.Parent.Behaviors.Each())
                    if (b is Terrain st && st.Enabled) { shadowTerrain = st; break; }
            }

            // Pair MeshFilters with MeshRenderers in order (no allocations).
            var behaviors = go.Behaviors;
            int nextMR = 0;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is MeshFilter f && f.Enabled)
                {
                    var mesh = f.Mesh;
                    if (mesh == null) continue;
                    if (!TryPairMeshRendererForFilter(behaviors, ref nextMR, mesh, out var mr) || mr == null || !mr.CastShadows)
                        continue;

                    if (shadowTerrain != null && ReferenceEquals(go, shadowTerrain.gameObject) && shadowTerrain.IsChunkedRenderingActive)
                        continue;

                    var sph = GetMeshSphere(mesh);
                    if (!SphereInsideFrustum(ref sph, world, planes)) continue;

                    var gpuMesh = cache.GetMesh(mesh);
                    var mvp = world * lightVP;

                    // Handle skinned mesh bone matrices in shadow pass
                    var skinned = mr as SkinnedMeshRenderer;
                    if (skinned != null)
                        skinned.EnsureBoneMatrices();

                    // First-class Surface ShadowCaster pass (for AlphaTest cutout surface shaders)
                    var shadowMat = mr.Material;
                    if (shadowMat != null && !string.IsNullOrWhiteSpace(shadowMat.ShaderAssetPath))
                    {
                        var absShader = ResolveShaderAbsPath(shadowMat.ShaderAssetPath);
                        var schema = ShaderFileParser.GetCachedSchema(absShader);
                        if (schema != null && schema.IsSurfaceShader && schema.RenderState.Queue == ShaderRenderQueue.AlphaTest)
                        {
                            var lib = ShaderLibrary.GetOrCreate(gl);
                            var surfShadow = lib.GetCustom(absShader!, ShaderPassType.ShadowCaster);
                            if (surfShadow != null)
                            {
                                surfShadow.Use();
                                surfShadow.SetMatrix4("uMVP", mvp);
                                surfShadow.SetMatrix4("uModel", world);
                                SN.Matrix4x4.Invert(world, out var invW);
                                surfShadow.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invW));
                                surfShadow.SetFloat("uRoughness", shadowMat.Roughness);
                                surfShadow.SetFloat("uMetallic", shadowMat.Metallic);

                                if (skinned != null && skinned.HasValidBoneMatrices)
                                {
                                    surfShadow.SetInt("uHasBones", 1);
                                    var bones = skinned.BoneMatrices!;
                                    var globals = GlobalUniforms.ForContext(gl);
                                    int boneCount = System.Math.Min(bones.Length, globals.MaxBones);
                                    globals.UpdateBones(bones.AsSpan(0, boneCount));
                                }
                                else
                                {
                                    surfShadow.SetInt("uHasBones", 0);
                                }

                                BindCustomStandardTextures(surfShadow, shadowMat, cache);
                                MaterialBinder.BindProperties(surfShadow, shadowMat, schema, cache);

                                if (mr.DoubleSided || schema.RenderState.Cull == ShaderCullMode.Off)
                                    gl.Disable(EnableCap.CullFace);
                                else
                                {
                                    gl.Enable(EnableCap.CullFace);
                                    gl.CullFace(TriangleFace.Front);
                                }

                                gpuMesh.Draw();
                                depthShader.Use();
                                continue;
                            }
                        }
                    }

                    depthShader.SetMatrix4("uMVP", mvp);

                    if (skinned != null && skinned.HasValidBoneMatrices)
                    {
                        depthShader.SetInt("uHasBones", 1);
                        var bones = skinned.BoneMatrices!;
                        var globals = GlobalUniforms.ForContext(gl);
                        int boneCount = System.Math.Min(bones.Length, globals.MaxBones);
                        globals.UpdateBones(bones.AsSpan(0, boneCount));
                    }
                    else
                    {
                        depthShader.SetInt("uHasBones", 0);
                    }

                    // Front-face culling: only render back faces into the shadow
                    // map. This prevents self-shadowing (shadow acne) on lit surfaces.
                    if (mr.DoubleSided)
                        gl.Disable(EnableCap.CullFace);
                    else
                    {
                        gl.Enable(EnableCap.CullFace);
                        gl.CullFace(TriangleFace.Front);
                    }
                    gpuMesh.Draw();
                }
            }

            var ch = go.Children;
            for (int i = 0; i < ch.Count; i++)
                RenderShadowNode(gl, depthShader, cache, ch[i], world, lightVP, planes);
        }

        // ==================================================================
        // PLANET TERRAIN rendering
        // ==================================================================

        public readonly struct PlanetAtmosphereRenderParams
        {
            public readonly bool Enabled;
            public readonly bool CloudsEnabled;
            public readonly SN.Vector3 SunDir;
            public readonly float SunIntensity;
            public readonly float Ambient;
            public readonly float GroundRadius;
            public readonly float AtmosphereHeight;
            public readonly float AtmosphereBlend;
            public readonly float RayleighStrength;
            public readonly float MieStrength;
            public readonly float DensityFalloff;
            public readonly float HorizonBlend;
            public readonly float SunsetBoost;
            public readonly int SampleCount;
            public readonly SN.Vector3 ZenithTint;
            public readonly SN.Vector3 HorizonTint;
            public readonly SN.Vector3 SkyTint;
            public readonly float CloudBaseHeight;
            public readonly float CloudTopHeight;
            public readonly float CloudCoverage;
            public readonly float CloudDensity;
            public readonly float CloudScale;
            public readonly float CloudDetail;
            public readonly float CloudSpeed;
            public readonly float CloudSoftness;
            public readonly float CloudLightResponse;
            public readonly float CloudSilverLining;
            public readonly SN.Vector3 CloudColor;
            public readonly SN.Vector3 CloudShadowColor;
            public readonly int CloudStepCount;

            public PlanetAtmosphereRenderParams(
                bool enabled,
                bool cloudsEnabled,
                SN.Vector3 sunDir,
                float sunIntensity,
                float ambient,
                float groundRadius,
                float atmosphereHeight,
                float atmosphereBlend,
                float rayleighStrength,
                float mieStrength,
                float densityFalloff,
                float horizonBlend,
                float sunsetBoost,
                int sampleCount,
                SN.Vector3 zenithTint,
                SN.Vector3 horizonTint,
                SN.Vector3 skyTint,
                float cloudBaseHeight,
                float cloudTopHeight,
                float cloudCoverage,
                float cloudDensity,
                float cloudScale,
                float cloudDetail,
                float cloudSpeed,
                float cloudSoftness,
                float cloudLightResponse,
                float cloudSilverLining,
                SN.Vector3 cloudColor,
                SN.Vector3 cloudShadowColor,
                int cloudStepCount)
            {
                Enabled = enabled;
                CloudsEnabled = cloudsEnabled;
                SunDir = sunDir;
                SunIntensity = sunIntensity;
                Ambient = ambient;
                GroundRadius = groundRadius;
                AtmosphereHeight = atmosphereHeight;
                AtmosphereBlend = atmosphereBlend;
                RayleighStrength = rayleighStrength;
                MieStrength = mieStrength;
                DensityFalloff = densityFalloff;
                HorizonBlend = horizonBlend;
                SunsetBoost = sunsetBoost;
                SampleCount = sampleCount;
                ZenithTint = zenithTint;
                HorizonTint = horizonTint;
                SkyTint = skyTint;
                CloudBaseHeight = cloudBaseHeight;
                CloudTopHeight = cloudTopHeight;
                CloudCoverage = cloudCoverage;
                CloudDensity = cloudDensity;
                CloudScale = cloudScale;
                CloudDetail = cloudDetail;
                CloudSpeed = cloudSpeed;
                CloudSoftness = cloudSoftness;
                CloudLightResponse = cloudLightResponse;
                CloudSilverLining = cloudSilverLining;
                CloudColor = cloudColor;
                CloudShadowColor = cloudShadowColor;
                CloudStepCount = cloudStepCount;
            }
        }

        /// <summary>
        /// Props on a planet were lit with the flat PBR sun while terrain uses a radial
        /// Lambert term, so placed meshes went nearly black. When the camera is inside
        /// an atmosphere shell, shaders add a sky fill along the surface normal.
        /// </summary>
        static void SetPlanetPropFill(ShaderProgram shader, SN.Vector3 camPosWorld)
        {
            // Linear: per-pixel fill inside the nearest atmosphere shell (uPlanetFillRadius), so a planet seen from
            // orbit still gets radial ambient. Gamma: legacy camera-inside-atmosphere switch (radius 0 = unbounded).
            bool perPixel = ProjectQualitySettings.LinearActive;
            float bestShellDist = float.MaxValue;
            SN.Vector3 bestCenter = default;
            float bestR = 0f;
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || planet.gameObject == null || !planet.IsActiveAndEnabled)
                    continue;
                var atmo = planet.Atmosphere;
                if (atmo == null || !atmo.Enabled)
                    continue;

                var center = planet.GetWorldCenter();
                float groundR = atmo.GroundRadiusOverride > 0.01f ? atmo.GroundRadiusOverride : planet.Config.Radius;
                float worldR = planet.Config.EffectiveWorldRadius;
                float atmoR = Math.Max(groundR, worldR) + planet.Config.SkyShellHeight(atmo.AtmosphereHeight);
                float d2 = (camPosWorld - center).LengthSquared();
                if (!perPixel)
                {
                    if (d2 > atmoR * atmoR)
                        continue;
                    shader.SetInt("uHasPlanetFill", 1);
                    shader.SetVector3("uPlanetCenter", center);
                    shader.SetFloat("uPlanetFillRadius", 0f);
                    return;
                }
                float shellD = MathF.Sqrt(d2) - atmoR;
                if (shellD < bestShellDist)
                {
                    bestShellDist = shellD;
                    bestCenter = center;
                    bestR = atmoR;
                }
            }

            if (perPixel && bestR > 0f)
            {
                shader.SetInt("uHasPlanetFill", 1);
                shader.SetVector3("uPlanetCenter", bestCenter);
                shader.SetFloat("uPlanetFillRadius", bestR);
                return;
            }
            shader.SetInt("uHasPlanetFill", 0);
        }

        /// <summary>
        /// When the camera lies inside an active planet's atmosphere shell, replaces
        /// <paramref name="ambient"/> with the same ambient term used by
        /// <see cref="RenderPlanetTerrain"/> / <see cref="ResolvePlanetAtmosphere"/> so
        /// standard forward materials (imported trees, props) match planet terrain lighting.
        /// </summary>
        /// <returns><c>true</c> if a matching planet atmosphere was found and applied.</returns>
        public static bool TryApplyPlanetAtmosphereAmbient(
            SN.Vector3 camPosWorld,
            Light? sceneLight,
            ref float ambient)
        {
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || planet.gameObject == null || !planet.IsActiveAndEnabled)
                    continue;
                var atmo = planet.Atmosphere;
                if (atmo == null || !atmo.Enabled)
                    continue;

                var center = planet.GetWorldCenter();
                float groundR = atmo.GroundRadiusOverride > 0.01f ? atmo.GroundRadiusOverride : planet.Config.EffectiveWorldRadius;
                float atmoR = groundR + planet.Config.SkyShellHeight(atmo.AtmosphereHeight);
                if ((camPosWorld - center).LengthSquared() > atmoR * atmoR)
                    continue;

                // Sun fallback only affects sky-tint fields inside Resolve; ambient comes from atmosphere.
                var prm = ResolvePlanetAtmosphere(planet, sceneLight, SN.Vector3.UnitY, ambient);
                ambient = prm.Ambient;
                return true;
            }

            return false;
        }

        public static PlanetAtmosphereRenderParams ResolvePlanetAtmosphere(
            PlanetTerrain planet,
            Light? sceneLight,
            SN.Vector3 fallbackSunDir,
            float fallbackAmbient)
        {
            var atmo = planet.Atmosphere;
            // Match terrain / rings: world crust radius, not raw Config.Radius (WorldRadiusScale).
            float radius = planet.Config?.EffectiveWorldRadius ?? planet.Radius;
            if (radius < 1f)
                radius = planet.Config?.Radius ?? planet.Radius;
            if (atmo != null && atmo.GroundRadiusOverride > 0.01f)
                radius = atmo.GroundRadiusOverride;
            float relief = planet.Config?.MaxSurfaceRelief() ?? 0f;

            SN.Vector3 sunDir = fallbackSunDir.LengthSquared() > 1e-5f
                ? SN.Vector3.Normalize(fallbackSunDir)
                : SN.Vector3.Normalize(new SN.Vector3(0.20f, 0.82f, 0.53f));
            if (atmo != null)
            {
                if (atmo.UseDirectionalLight && sceneLight?.Type == LightType.Directional && sceneLight.gameObject != null)
                {
                    var world = TransformUtil.WorldFromTransform(sceneLight.gameObject.Transform);
                    var fwd = new SN.Vector3(world.M13, world.M23, world.M33);
                    if (fwd.LengthSquared() > 1e-6f) sunDir = SN.Vector3.Normalize(fwd);
                }
                else
                {
                    sunDir = atmo.SunDirectionOverride;
                }
            }

            float sunIntensity = atmo?.SunIntensity ?? 1f;
            var zenith = atmo?.ZenithTint ?? new SN.Vector3(0.26f, 0.40f, 0.92f);
            var horizon = atmo?.HorizonTint ?? new SN.Vector3(0.82f, 0.86f, 0.98f);
            float sunUp = Math.Clamp(sunDir.Y * 0.5f + 0.5f, 0f, 1f);
            var skyTint = SN.Vector3.Lerp(horizon, zenith, sunUp);
            skyTint *= 0.35f + sunIntensity * 0.65f;

            return new PlanetAtmosphereRenderParams(
                enabled: atmo?.Enabled ?? false,
                cloudsEnabled: atmo?.EnableClouds ?? false,
                sunDir: sunDir,
                sunIntensity: Math.Max(0.01f, sunIntensity),
                ambient: Math.Clamp(atmo?.Ambient ?? fallbackAmbient, 0f, 1f),
                groundRadius: Math.Max(1f, radius),
                atmosphereHeight: Math.Max(1f, (atmo?.AtmosphereHeight ?? 120f) + relief),
                atmosphereBlend: Math.Clamp(atmo?.AtmosphereBlend ?? 0.45f, 0f, 1.25f),
                rayleighStrength: Math.Max(0f, atmo?.RayleighStrength ?? 1.0f),
                mieStrength: Math.Max(0f, atmo?.MieStrength ?? 0.30f),
                densityFalloff: Math.Max(0.1f, atmo?.DensityFalloff ?? 1.25f),
                horizonBlend: Math.Max(0f, atmo?.HorizonBlend ?? 1.0f),
                sunsetBoost: Math.Max(0f, atmo?.SunsetBoost ?? 1.0f),
                sampleCount: Math.Clamp(atmo?.SampleCount ?? 8, 2, 32),
                zenithTint: zenith,
                horizonTint: horizon,
                skyTint: skyTint,
                cloudBaseHeight: Math.Max(1f, (atmo?.CloudBaseHeight ?? 120f) + relief),
                cloudTopHeight: Math.Max(2f, (atmo?.CloudTopHeight ?? 220f) + relief),
                cloudCoverage: Math.Clamp(atmo?.CloudCoverage ?? 0.46f, 0f, 1f),
                cloudDensity: Math.Max(0f, atmo?.CloudDensity ?? 1.0f),
                cloudScale: Math.Clamp(atmo?.CloudScale ?? 3.5f, 0.25f, 24f),
                cloudDetail: Math.Max(0.1f, atmo?.CloudDetail ?? 2.0f),
                cloudSpeed: Math.Max(0f, atmo?.CloudSpeed ?? 0.025f),
                cloudSoftness: Math.Clamp(atmo?.CloudSoftness ?? 0.30f, 0.01f, 1.0f),
                cloudLightResponse: Math.Max(0f, atmo?.CloudLightResponse ?? 0.9f),
                cloudSilverLining: Math.Max(0f, atmo?.CloudSilverLining ?? 0.65f),
                cloudColor: atmo?.CloudColor ?? new SN.Vector3(1.0f, 0.99f, 0.97f),
                cloudShadowColor: atmo?.CloudShadowColor ?? new SN.Vector3(0.36f, 0.44f, 0.58f),
#if XBOX_UWP
                cloudStepCount: Math.Clamp(Math.Min(atmo?.CloudStepCount ?? 16, 12), 4, 12));
#else
                cloudStepCount: Math.Clamp(atmo?.CloudStepCount ?? 16, 4, 24));
#endif
        }

        /// <summary>
        /// Draw streamed planet grass/trees on top of the planet crust mesh.
        /// Must run after <see cref="RenderPlanetTerrain"/> so terrain does not overpaint vegetation.
        /// </summary>
        public static void RenderPlanetVegetationAfterTerrain(
            GL gl,
            ShaderProgram standardShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            float diffuseK,
            float ambient,
            bool lightIsPoint,
            SN.Vector3 lightPosW,
            float lightRange,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            SN.Vector3 sunShineDir,
            bool isES = true,
            SN.Vector3 lightColor = default,
            CascadedShadowMap? cascadedShadow = null,
            bool allowWholePlanetForestCanopies = false,
            GpuPassTimers? timers = null)
        {
            // Instanced grass, near-ring GPU trees, and whole-planet canopies are not scene meshes.
            // The dedicated pass also draws GameObject tree meshes; with that pass off, GameObject
            // trees still come from the main scene walk, but instanced layers must draw here at all altitudes.
            if (!PlanetVegetationSystem.AnyUseDedicatedRenderPass)
            {
                var effLightColor = lightColor == default ? new SN.Vector3(1f, 1f, 1f) : lightColor;
                if (allowWholePlanetForestCanopies)
                    RenderPlanetWholePlanetForest(gl, cache, view, proj, camPos, lightDir, ambient, diffuseK, effLightColor);
                RenderPlanetGpuTreeBatches(
                    gl, standardShader, cache, view, proj, camPos,
                    lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
                    shadowFBO, shadowVP, sunShineDir, effLightColor, cascadedShadow);
                timers?.Begin(GpuPass.PlanetGrass);
                RenderPlanetGpuGrassBatches(gl, cache, view, proj, camPos, lightDir, ambient, diffuseK, effLightColor);
                return;
            }

            AsteroidField.RefreshAll();
            Asteroid.RefreshAll();
            var viewProj = view * proj;
            var planes = s_planes ??= new Plane[6];
            ExtractFrustumPlanes(viewProj, planes);
            var globals = GlobalUniforms.ForContext(gl);
            var renderCtx = new RenderContext
            {
                View = view,
                Proj = proj,
                CamPos = camPos,
                LightDir = lightDir,
                LightColor = lightColor == default ? new SN.Vector3(1f, 1f, 1f) : lightColor,
                DiffuseK = diffuseK,
                Ambient = ambient,
                ShadowVP = shadowVP,
                ShadowFBO = shadowFBO,
                CascadedShadow = cascadedShadow,
                SunShineDir = sunShineDir,
                StandardShader = standardShader,
                Cache = cache,
                Globals = globals,
                IsES = isES,
                PlanetFoliagePass = true
            };
            RenderPlanetVegetation(
                gl, standardShader, cache, view, proj, planes, camPos,
                lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
                shadowFBO, shadowVP, sunShineDir, in renderCtx, allowWholePlanetForestCanopies, timers);
        }

        static void RenderPlanetVegetation(
            GL gl,
            ShaderProgram standardShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            Plane[] planes,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            float diffuseK,
            float ambient,
            bool lightIsPoint,
            SN.Vector3 lightPosW,
            float lightRange,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            SN.Vector3 sunShineDir,
            in RenderContext renderCtx,
            bool allowWholePlanetForestCanopies,
            GpuPassTimers? timers)
        {
            if (!PlanetVegetationSystem.AnyUseDedicatedRenderPass)
                return;

            var vegOpaque = s_planetVegOpaque ??= new List<DrawItem>(512);
            var vegTransparent = s_planetVegTransparent ??= new List<DrawItem>(64);
            vegOpaque.Clear();
            vegTransparent.Clear();

            var systems = PlanetVegetationSystem.ActiveSystems;
            bool prevSkip = SkipPlanetVegetationDraws;
            SkipPlanetVegetationDraws = false;
            try
            {
                for (int s = 0; s < systems.Count; s++)
                {
                    var sys = systems[s];
                    if (sys == null || !sys.IsActiveAndEnabled || !sys.UseDedicatedRenderPass)
                        continue;

                    var root = sys.RuntimeDrawRoot;
                    if (root == null || sys.TerrainGameObject == null)
                        continue;

                    var planetWorld = SceneGraphUtil.AccumulateWorld(sys.TerrainGameObject);
                    GatherDrawItems(root, planetWorld, view, proj, planes, vegOpaque, vegTransparent);
                }
            }
            finally
            {
                SkipPlanetVegetationDraws = prevSkip;
            }

            if (vegOpaque.Count > 0 || vegTransparent.Count > 0)
            {
            bool hasShadow = renderCtx.CascadedShadow != null || shadowFBO?.DepthTexture != null;
            var windDir = WindSystem.Direction.LengthSquared() > 1e-6f
                ? SN.Vector3.Normalize(WindSystem.Direction)
                : SN.Vector3.UnitX;
            GameRenderPipeline.ExtractNearFar(in proj, out float nearP, out float farP);
            renderCtx.Globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time, nearPlane: nearP, farPlane: farP);
            renderCtx.Globals.UpdateLighting(
                lightDir, diffuseK, renderCtx.LightColor, ambient,
                lightIsPoint, lightPosW, lightRange,
                hasShadow, in shadowVP,
                cascadeCount: hasShadow ? 1 : 0,
                cascadeSplits: new SN.Vector4(1000f, 1000f, 1000f, 1000f),
                windDir: windDir,
                windTime: WindSystem.Time);
            BindNearestPointLights(renderCtx.Globals, camPos, lightIsPoint ? lightPosW : null);

            StandardMaterialDraw.BeginPass();
            s_passBoundProgram = null;
            standardShader.Use();
            standardShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);
            standardShader.SetInt("uDebugViewMode", (int)DebugViewMode);
            if (hasShadow)
            {
                standardShader.SetFloat("uShadowBias", 0.008f);
                standardShader.SetVector3("uSunDir", sunShineDir);
                BindShadowMapsToShader(standardShader, shadowFBO, renderCtx.CascadedShadow, 7);
            }
            BindEnvMapToShader(gl, standardShader, camPos, 12, secondUnit: 14);

            gl.Enable(EnableCap.DepthTest);
            gl.DepthMask(true);
            gl.Disable(EnableCap.Blend);
            gl.Enable(EnableCap.PolygonOffsetFill);
            gl.PolygonOffset(-1f, -1f);

            for (int i = 0; i < vegOpaque.Count; i++)
                DrawMeshItem(gl, standardShader, cache, vegOpaque[i], in renderCtx);

            gl.Disable(EnableCap.PolygonOffsetFill);

            if (vegTransparent.Count > 0)
            {
                vegTransparent.Sort((a, b) => b.SortZ.CompareTo(a.SortZ));
                gl.Enable(EnableCap.Blend);
                gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                gl.DepthMask(false);
                if (renderCtx.IsES)
                {
                    gl.DepthFunc(DepthFunction.Lequal);
                    gl.Enable(EnableCap.PolygonOffsetFill);
                    gl.PolygonOffset(-1f, -1f);
                }
                else
                    gl.DepthFunc(DepthFunction.Less);
                for (int i = 0; i < vegTransparent.Count; i++)
                    DrawMeshItem(gl, standardShader, cache, vegTransparent[i], in renderCtx);
                gl.DepthFunc(DepthFunction.Less);
                if (renderCtx.IsES)
                {
                    gl.Disable(EnableCap.PolygonOffsetFill);
                    gl.PolygonOffset(0f, 0f);
                }
                gl.DepthMask(true);
                gl.Disable(EnableCap.Blend);
            }
            }

            if (allowWholePlanetForestCanopies)
                RenderPlanetWholePlanetForest(gl, cache, view, proj, camPos, lightDir, ambient, diffuseK, renderCtx.LightColor);
            RenderPlanetGpuTreeBatches(
                gl, standardShader, cache, view, proj, camPos,
                lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
                shadowFBO, shadowVP, sunShineDir, renderCtx.LightColor, renderCtx.CascadedShadow);
            PlanetScatterRenderer.RenderAll(
                gl, standardShader, cache, view, proj, camPos,
                lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
                shadowFBO, shadowVP, sunShineDir, renderCtx.LightColor, renderCtx.CascadedShadow,
                HdrOutputActive, (int)DebugViewMode);
            timers?.Begin(GpuPass.PlanetGrass);
            RenderPlanetGpuGrassBatches(gl, cache, view, proj, camPos, lightDir, ambient, diffuseK, renderCtx.LightColor);
        }

        static void RenderPlanetWholePlanetForest(
            GL gl,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            float ambient,
            float diffuseK,
            SN.Vector3 lightColor)
        {
            var planets = PlanetTerrain.ActivePlanets;
            if (planets.Count == 0) return;

            var systems = PlanetVegetationSystem.ActiveSystems;
            for (int p = 0; p < planets.Count; p++)
            {
                var terrain = planets[p];
                if (terrain?.gameObject == null || terrain.Config == null || !terrain.IsActiveAndEnabled || !terrain.HasBakedStandSurface)
                    continue;

                // Tier 2 low-poly canopies are only for very long-range / orbital SceneView inspection.
                float planetWorldRadius = Math.Max(1f, terrain.Config.EffectiveWorldRadius) * Math.Max(0.0001f, terrain.GetWorldRadiusScale());
                float camAltitude = (camPos - terrain.GetWorldCenter()).Length() - planetWorldRadius;
                float minOrbitalAltitude = MathF.Min(450f, planetWorldRadius * 0.45f);
                if (camAltitude < minOrbitalAltitude)
                    continue;

                PlanetVegetationSystem? veg = null;
                for (int s = 0; s < systems.Count; s++)
                {
                    if (ReferenceEquals(systems[s]?.TerrainGameObject, terrain.gameObject))
                    {
                        veg = systems[s];
                        break;
                    }
                }

                var planetWorld = SceneGraphUtil.AccumulateWorld(terrain.gameObject);
                SN.Vector3 nearAnchorLocal = SN.Vector3.Zero;
                float crossInner = 0f, crossOuter = 0f;
                veg?.GetNearForestCrossfade(camPos, out nearAnchorLocal, out crossInner, out crossOuter);

                PlanetWholePlanetForest.Render(
                    gl, cache, terrain, veg, planetWorld, view, proj, camPos,
                    lightDir, ambient, diffuseK, lightColor,
                    nearAnchorLocal, crossInner, crossOuter, HdrOutputActive);
            }
        }

        static void RenderPlanetGpuTreeBatches(
            GL gl,
            ShaderProgram standardShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            float diffuseK,
            float ambient,
            bool lightIsPoint,
            SN.Vector3 lightPosW,
            float lightRange,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            SN.Vector3 sunShineDir,
            SN.Vector3 lightColor,
            CascadedShadowMap? cascadedShadow)
        {
            var systems = PlanetVegetationSystem.ActiveSystems;
            for (int s = 0; s < systems.Count; s++)
            {
                var sys = systems[s];
                if (sys?.TerrainGameObject == null || !sys.IsActiveAndEnabled)
                    continue;
                sys.EnsurePrebuiltWholePlanetTrees();
                var planetWorld = SceneGraphUtil.AccumulateWorld(sys.TerrainGameObject);
                PlanetGpuTrees.Render(
                    gl, standardShader, cache, sys, planetWorld, view, proj, camPos,
                    lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
                    shadowFBO, shadowVP, sunShineDir, lightColor, cascadedShadow,
                    HdrOutputActive, (int)DebugViewMode);
            }
        }

        static void RenderPlanetGpuGrassBatches(
            GL gl,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            float ambient,
            float diffuseK,
            SN.Vector3 lightColor)
        {
            var systems = PlanetVegetationSystem.ActiveSystems;
            for (int s = 0; s < systems.Count; s++)
            {
                var sys = systems[s];
                if (sys?.TerrainGameObject == null || !sys.IsActiveAndEnabled)
                    continue;
                var planetWorld = SceneGraphUtil.AccumulateWorld(sys.TerrainGameObject);
                PlanetGpuGrass.Render(gl, cache, sys, planetWorld, view, proj, camPos, lightDir, ambient, diffuseK, lightColor);
            }
        }

        [ThreadStatic] private static List<DrawItem>? s_planetVegOpaque;
        [ThreadStatic] private static List<DrawItem>? s_planetVegTransparent;

        public static void RenderPlanetTerrain(
            GL gl,
            ShaderProgram planetShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            PlanetTerrain planet,
            in PlanetAtmosphereRenderParams atmo,
            SN.Vector3 lightDir,
            float diffuseK,
            SN.Vector3 camPos,
            SN.Vector3 planetCenter,
            GPUFramebuffer? shadowFBO,
            in SN.Matrix4x4 shadowVP,
            CascadedShadowMap? cascadedShadow = null)
        {
            if (planet.Config == null || planet.gameObject == null || !planet.IsActiveAndEnabled)
                return;

            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Lequal);
            gl.DepthMask(true);

            var vp = view * proj;
            ExtractFrustumPlanes(vp, out var frustumPlanes);

            var globals = GlobalUniforms.ForContext(gl);
            bool hasShadow = cascadedShadow != null || shadowFBO != null;
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time);
            globals.UpdateLighting(
                lightDir, diffuseK, SN.Vector3.One, atmo.Ambient,
                lightIsPoint: false, SN.Vector3.Zero, 0f,
                hasShadow: hasShadow, in shadowVP);
            BindNearestPointLights(globals, camPos);

            planetShader.Use();
            planetShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);
            planetShader.SetVector3("uPlanetCenter", planetCenter);
            float radiusWorld = MathF.Max(1f, planet.Config.EffectiveWorldRadius);
            if (radiusWorld < 2f)
                radiusWorld = MathF.Max(1f, atmo.GroundRadius);
            planetShader.SetFloat("uPlanetRadius", radiusWorld);
            planetShader.SetFloat("uPlanetGroundQuality", PlanetGroundQuality());
            ResolveWeatherOverlays(planet, out float wetness, out float snowCoverage, out float weatherOn, out float cloudiness);
            planetShader.SetFloat("uWetness", wetness);
            planetShader.SetFloat("uSnowCoverage", snowCoverage);
            planetShader.SetFloat("uWeatherEnabled", weatherOn);
            planetShader.SetFloat("uCloudiness", cloudiness);

            planetShader.SetInt("uAtmoEnabled", atmo.Enabled ? 1 : 0);
            planetShader.SetVector3("uAtmoSunDir", atmo.SunDir);
            planetShader.SetFloat("uAtmoSunIntensity", atmo.SunIntensity);
            planetShader.SetFloat("uAtmoBlend", atmo.AtmosphereBlend);
            planetShader.SetFloat("uAtmoRayleigh", atmo.RayleighStrength);
            planetShader.SetFloat("uAtmoMie", atmo.MieStrength);
            planetShader.SetFloat("uAtmoDensityFalloff", atmo.DensityFalloff);
            planetShader.SetFloat("uAtmoHorizonBlend", atmo.HorizonBlend);
            planetShader.SetFloat("uAtmoSunsetBoost", atmo.SunsetBoost);
            planetShader.SetFloat("uAtmoHeight", atmo.AtmosphereHeight);
            planetShader.SetInt("uAtmoSampleCount", atmo.SampleCount);
            planetShader.SetVector3("uAtmoZenithTint", atmo.ZenithTint);
            planetShader.SetVector3("uAtmoHorizonTint", atmo.HorizonTint);
            planetShader.SetVector3("uAtmoSkyTint", atmo.SkyTint);

            // Forward planet terrain multi-light + interior cave probe binding (skipped silently on GBUFFER_PASS).
            BindPlanetForwardLightsAndProbes(planetShader, cache, camPos);

            // Units 7..10: 4-cascade CSM shadows (or single shadowFBO / safe 2D fallback so
            // no sampler2D shadow uniform remains on unit 0 where uBiomeTexArray is sampler2DArray).
            BindShadowMapsToShader(
                planetShader,
                hasShadow ? shadowFBO : null,
                hasShadow ? cascadedShadow : null,
                7,
                cache);

            BindBiomeTextures(gl, planetShader, cache, planet.Config.Biomes);
            BindPlanetSplatAtlases(planetShader, cache, planet);

            var go = planet.gameObject;
            var parentWorld = SceneGraphUtil.AccumulateWorld(go);
            var renderableLeaves = planet.ChunkManager?.GetRenderableLeaves();
            if (renderableLeaves == null)
            {
                gl.DepthFunc(DepthFunction.Less);
                return;
            }

            float camRadial = (camPos - planetCenter).Length();
            float localCrustWorld = radiusWorld;
            if (planet.TryGetSphereDirectionAtWorldPos(camPos, out var camDir))
                localCrustWorld = planet.SampleLocalCrustRadius(camDir) * planet.GetWorldRadiusScale();
            // Only when the camera is actually under this column. The old 0.97-radius
            // test and the below-crust latch were true on low ground, which drew cave
            // meshes through the shell and turned culling off.
            bool underLocalCrust = camRadial < localCrustWorld - 2.5f;
            // Standing at a dug tunnel mouth (pit wall or floor hole) the camera is
            // still over the crust, but the tunnel behind the opening must be drawn
            // or the mouth reads as a hole into the void.
            bool drawCaves = underLocalCrust
                || planet.ShellMouthOverlapsLocal(planet.WorldToLocal(camPos), planet.WorldToLocalLength(12f));
            if (underLocalCrust)
                gl.Disable(EnableCap.CullFace);
            else
            {
                gl.Enable(EnableCap.CullFace);
                gl.CullFace(TriangleFace.Back);
            }

            planetShader.SetMatrix4("uModel", parentWorld);
            SN.Matrix4x4.Invert(parentWorld, out var invWorld);
            planetShader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invWorld));

            float occluder = underLocalCrust ? 0f : radiusWorld * PlanetVisibility.OccluderScale;
            float leafScale = MaxAxisScale(in parentWorld);
            var order = s_leafDrawOrder ??= new List<(float Distance, int Index)>(128);
            order.Clear();
            for (int i = 0; i < renderableLeaves.Count; i++)
            {
                var bounded = renderableLeaves[i].GeneratedMesh;
                if (bounded != null && ChunkVisible(bounded, in parentWorld, leafScale, frustumPlanes, camPos, planetCenter, occluder, out float nearest))
                    order.Add((nearest, i));
            }
            PlanetVisibility.SortNearestFirst(order);

            for (int o = 0; o < order.Count; o++)
            {
                var leaf = renderableLeaves[order[o].Index];
                var mesh = leaf.GeneratedMesh;
                if (mesh == null) continue;

                var gpuMesh = cache.GetMesh(mesh);
                gpuMesh.Draw();

                var cave = leaf.GeneratedCaveMesh;
                if (cave == null || !drawCaves) continue;
                gl.Disable(EnableCap.CullFace);
                cache.GetMesh(cave).Draw();
                if (!underLocalCrust)
                {
                    gl.Enable(EnableCap.CullFace);
                    gl.CullFace(TriangleFace.Back);
                }
            }

            gl.DepthFunc(DepthFunction.Less);
            gl.Enable(EnableCap.CullFace);
            gl.CullFace(TriangleFace.Back);
        }

        [ThreadStatic] private static List<(float Distance, int Index)>? s_leafDrawOrder;

        static float MaxAxisScale(in SN.Matrix4x4 m)
            => MathF.Max(new SN.Vector3(m.M11, m.M12, m.M13).Length(),
                MathF.Max(new SN.Vector3(m.M21, m.M22, m.M23).Length(), new SN.Vector3(m.M31, m.M32, m.M33).Length()));

        /// <summary>Frustum and planet-horizon test for one chunk mesh. <paramref name="nearest"/> is the distance to its bounding sphere.</summary>
        static bool ChunkVisible(Mesh mesh, in SN.Matrix4x4 world, float scale, SN.Vector4[] frustum,
            SN.Vector3 camPos, SN.Vector3 planetCenter, float occluderRadius, out float nearest)
        {
            mesh.GetLocalBounds(out var bMin, out var bMax);
            var center = SN.Vector3.Transform((bMin + bMax) * 0.5f, world);
            float radius = (bMax - bMin).Length() * 0.5f * scale + 2f;
            nearest = MathF.Max(0f, (center - camPos).Length() - radius);
            return SphereInFrustum(frustum, center, radius)
                && !PlanetVisibility.BehindHorizon(camPos - planetCenter, center - planetCenter, radius, occluderRadius);
        }

        static void BindPlanetSplatAtlases(ShaderProgram shader, ResourceCache cache, PlanetTerrain planet)
        {
            // Units 2, 3, 4: uPlanetSplat0, uPlanetSplat1, uPlanetDigAtlas.
            // Always assign these sampler2D uniforms away from unit 0 (which holds sampler2DArray uBiomeTexArray)
            // even on early-return paths so OpenGL ES 3.0 / ANGLE never sees a sampler type collision on unit 0.
            var surface = planet.SurfaceCubemap;
            if (surface == null)
            {
                var white = cache.GetWhiteTexture();
                white.Bind(TextureUnit.Texture2);
                shader.SetTexture("uPlanetSplat0", 2);
                white.Bind(TextureUnit.Texture3);
                shader.SetTexture("uPlanetSplat1", 3);
#if !XBOX_UWP
                cache.GetBlackTexture().Bind(TextureUnit.Texture4);
                shader.SetTexture("uPlanetDigAtlas", 4);
#endif
                shader.SetInt("uUsePlanetSplat", 0);
                shader.SetInt("uUsePlanetDig", 0);
                return;
            }

#if XBOX_UWP
            // Dig stays off (R32F atlas). Splat paints rock versus dirt. One cubemap face
            // per frame (12 frames total) so SwapBuffers survives Dev Mode App budgets.
            shader.SetInt("uUsePlanetDig", 0);
            if (!surface.HasBaseHeights || surface.Splat0 == null || surface.Splat1 == null)
            {
                var white = cache.GetWhiteTexture();
                white.Bind(TextureUnit.Texture2);
                shader.SetTexture("uPlanetSplat0", 2);
                white.Bind(TextureUnit.Texture3);
                shader.SetTexture("uPlanetSplat1", 3);
                shader.SetInt("uUsePlanetSplat", 0);
                return;
            }

            int xboxSplatVersion = surface.SplatVersion;
            var (xboxSplat0, xboxSplat1, xboxNeedsUpload) = cache.GetPlanetSplatTextures(planet, xboxSplatVersion);
            if (xboxNeedsUpload)
            {
                if (_planetSplatUploadVersion != xboxSplatVersion)
                {
                    _planetSplatUploadVersion = xboxSplatVersion;
                    _planetSplatUploadFace = 0;
                    xboxSplat0.EnsureRgba8AtlasStorage(surface.Resolution);
                    xboxSplat1.EnsureRgba8AtlasStorage(surface.Resolution);
                }

                int res = surface.Resolution;
                int face = _planetSplatUploadFace;
                if (face < 6)
                    xboxSplat0.UploadRgba8AtlasFace(surface.Splat0[face], res, face);
                else if (face < 12)
                    xboxSplat1.UploadRgba8AtlasFace(surface.Splat1[face - 6], res, face - 6);

                _planetSplatUploadFace = face + 1;
                if (_planetSplatUploadFace >= 12)
                {
                    cache.SetPlanetSplatVersion(planet, xboxSplatVersion);
                    _planetSplatUploadFace = 0;
                    _planetSplatUploadPhase = 0;
                    Log.Info($"[Planet] Xbox splat atlases uploaded {res}px (12 faces)");
                }
                else
                {
                    var pendingWhite = cache.GetWhiteTexture();
                    pendingWhite.Bind(TextureUnit.Texture2);
                    shader.SetTexture("uPlanetSplat0", 2);
                    pendingWhite.Bind(TextureUnit.Texture3);
                    shader.SetTexture("uPlanetSplat1", 3);
                    shader.SetInt("uUsePlanetSplat", 0);
                    return;
                }
            }

            xboxSplat0.Bind(TextureUnit.Texture2);
            shader.SetTexture("uPlanetSplat0", 2);
            xboxSplat1.Bind(TextureUnit.Texture3);
            shader.SetTexture("uPlanetSplat1", 3);
            shader.SetInt("uUsePlanetSplat", 1);
            return;
#else
            // Scratch cubemap during an in-flight graph bake has empty splat —
            // keep vertex biome blends so the first dig cannot paint the planet dirt.
            if (!surface.HasBaseHeights)
            {
                var pendingWhite = cache.GetWhiteTexture();
                pendingWhite.Bind(TextureUnit.Texture2);
                shader.SetTexture("uPlanetSplat0", 2);
                pendingWhite.Bind(TextureUnit.Texture3);
                shader.SetTexture("uPlanetSplat1", 3);
                shader.SetInt("uUsePlanetSplat", 0);
                int pendingHeightVersion = surface.HeightVersion;
                var (pendingDig, pendingDigUpload) = cache.GetPlanetHeightTexture(planet, pendingHeightVersion);
                if (pendingDigUpload)
                {
                    pendingDig.UploadRedFloatFaces(surface.HeightDelta, surface.Resolution);
                    cache.SetPlanetHeightVersion(planet, pendingHeightVersion);
                }
                pendingDig.Bind(TextureUnit.Texture4);
                shader.SetTexture("uPlanetDigAtlas", 4);
                shader.SetInt("uUsePlanetDig", 1);
                return;
            }

            int splatVersion = surface.SplatVersion;
            var (splat0, splat1, needsUpload) = cache.GetPlanetSplatTextures(planet, splatVersion);
            if (needsUpload)
            {
                int res = surface.Resolution;
                splat0.UploadRgba16FloatFaces(surface.Splat0, res);
                splat1.UploadRgba16FloatFaces(surface.Splat1, res);
                cache.SetPlanetSplatVersion(planet, splatVersion);
            }

            splat0.Bind(TextureUnit.Texture2);
            shader.SetTexture("uPlanetSplat0", 2);
            splat1.Bind(TextureUnit.Texture3);
            shader.SetTexture("uPlanetSplat1", 3);
            shader.SetInt("uUsePlanetSplat", 1);

            int heightVersion = surface.HeightVersion;
            var (digAtlas, digNeedsUpload) = cache.GetPlanetHeightTexture(planet, heightVersion);
            if (digNeedsUpload)
            {
                int res = surface.Resolution;
                digAtlas.UploadRedFloatFaces(surface.HeightDelta, res);
                cache.SetPlanetHeightVersion(planet, heightVersion);
            }
            digAtlas.Bind(TextureUnit.Texture4);
            shader.SetTexture("uPlanetDigAtlas", 4);
            shader.SetInt("uUsePlanetDig", 1);
#endif
        }

        private static void ExtractFrustumPlanes(in SN.Matrix4x4 vp, out SN.Vector4[] planes)
        {
            planes = new SN.Vector4[6];
            planes[0] = new SN.Vector4(vp.M14 + vp.M11, vp.M24 + vp.M21, vp.M34 + vp.M31, vp.M44 + vp.M41); // Left
            planes[1] = new SN.Vector4(vp.M14 - vp.M11, vp.M24 - vp.M21, vp.M34 - vp.M31, vp.M44 - vp.M41); // Right
            planes[2] = new SN.Vector4(vp.M14 + vp.M12, vp.M24 + vp.M22, vp.M34 + vp.M32, vp.M44 + vp.M42); // Bottom
            planes[3] = new SN.Vector4(vp.M14 - vp.M12, vp.M24 - vp.M22, vp.M34 - vp.M32, vp.M44 - vp.M42); // Top
            planes[4] = new SN.Vector4(vp.M14 + vp.M13, vp.M24 + vp.M23, vp.M34 + vp.M33, vp.M44 + vp.M43); // Near
            planes[5] = new SN.Vector4(vp.M14 - vp.M13, vp.M24 - vp.M23, vp.M34 - vp.M33, vp.M44 - vp.M43); // Far
            for (int i = 0; i < 6; i++)
            {
                float len = new SN.Vector3(planes[i].X, planes[i].Y, planes[i].Z).Length();
                if (len > 0.0001f) planes[i] /= len;
            }
        }

        private static bool SphereInFrustum(SN.Vector4[] planes, SN.Vector3 center, float radius)
        {
            for (int i = 0; i < 6; i++)
            {
                float dist = planes[i].X * center.X + planes[i].Y * center.Y + planes[i].Z * center.Z + planes[i].W;
                if (dist < -radius) return false;
            }
            return true;
        }

        // Keep CPU textures cached globally; convert to GPU per-context via ResourceCache.
        private static Texture2D?[]? _boundBiomeTex2D;
        private static Texture2D?[]? _boundBiomeUnderTex2D;
        private static string?[]? _boundBiomePaths;
        private static string?[]? _boundBiomeUnderPaths;
        private static bool _biomeTexDirty = true;
        private static int _biomeLoadCursor;
#if XBOX_UWP
        private static bool _biomeMetaReady;
        private static int _biomeLoadFrame = -1;
        private static int _planetSplatUploadPhase; // Xbox legacy; face index uses _planetSplatUploadFace
        private static int _planetSplatUploadFace; // Xbox: 0..11 (splat0 faces, then splat1)
        private static int _planetSplatUploadVersion = int.MinValue;
        static int _xboxVegUnlockFrame;
#endif

        /// <summary>
        /// Xbox: true while biome decode, height bake, or splat atlas faces are still landing.
        /// </summary>
        public static bool XboxHoldHeavyWork
        {
            get
            {
#if !XBOX_UWP
                return false;
#else
                if (BiomeTexturesStreaming)
                    return true;
                if (_planetSplatUploadFace > 0)
                    return true;
                foreach (var planet in PlanetTerrain.ActivePlanets)
                {
                    if (planet?.Config == null) continue;
                    if (planet.SurfaceBakePending)
                        return true;
                    var surface = planet.SurfaceCubemap;
                    if (surface == null || !surface.HasBaseHeights)
                        return true;
                }
                return false;
#endif
            }
        }

        /// <summary>
        /// Xbox: hold plant spawn/draw through settle, then ~3s more so the first
        /// vegetation wave cannot dump dozens of mesh/texture uploads in one SwapBuffers.
        /// </summary>
        public static bool XboxHoldVegetation
        {
            get
            {
#if !XBOX_UWP
                return false;
#else
                if (XboxHoldHeavyWork)
                {
                    _xboxVegUnlockFrame = 0;
                    return true;
                }
                if (_xboxVegUnlockFrame == 0)
                    _xboxVegUnlockFrame = Time.frameCount + 90;
                return Time.frameCount < _xboxVegUnlockFrame;
#endif
            }
        }
        private static float[]? _cachedTiling;
        private static float[]? _cachedUnderTiling;
        private static SN.Vector3[]? _cachedBaseColor;
        private static SN.Vector3[]? _cachedUnderColor;
        private static int[]? _cachedHasUnder;
        // Under maps share the 16-unit GLES budget with top/splat/dig/shadow: biomes 0-3.
        private const int MaxBoundUnderBiomes = 4;
#if XBOX_UWP
        private const int BiomeCpuMaxEdge = 1024;
#else
        private const int BiomeCpuMaxEdge = 2048;
#endif

        public static void ResetBiomeTexDebug()
        {
            s_biomeTexSets.Clear();
            _biomeTexDirty = true;
            _biomeLoadCursor = 0;
#if XBOX_UWP
            _biomeMetaReady = false;
            _biomeLoadFrame = -1;
#endif
        }

        /// <summary>True while planet biome CPU textures are still trickling in one-per-frame.</summary>
        public static bool BiomeTexturesStreaming => _biomeTexDirty;

        static void ResolveWeatherOverlays(
            PlanetTerrain planet,
            out float wetness,
            out float snowCoverage,
            out float weatherOn,
            out float cloudiness)
        {
            wetness = 0f;
            snowCoverage = 0f;
            weatherOn = 0f;
            cloudiness = 0f;
            if (UnderwaterQuery.AnyPlayerPlanetSubmerged())
                return;

            var behaviors = planet.gameObject?.Behaviors;
            if (behaviors != null)
            {
                for (int i = 0; i < behaviors.Count; i++)
                {
                    if (behaviors[i] is not PlanetWeatherController wx || !wx.EnableWeather || !wx.IsActiveAndEnabled)
                        continue;
                    wetness = Math.Max(wx.Wetness, wx.RainIntensity * 0.92f);
                    snowCoverage = Math.Max(wx.SnowCoverage, BiomeWeatherRuntime.EffectiveSnowCover);
                    if (wx.SnowIntensity > 0.05f)
                        snowCoverage = Math.Max(snowCoverage, 0.9f);
                    cloudiness = Math.Clamp(wx.Cloudiness, 0f, 1f);
                    if (wx.CurrentState != PlanetWeatherState.Clear)
                        cloudiness = Math.Max(cloudiness, 0.55f);
                    weatherOn = (wetness > 0.02f || snowCoverage > 0.02f || wx.RainIntensity > 0.05f
                        || cloudiness > 0.35f) ? 1f : 0f;
                    return;
                }
            }

            // Fallback when the controller isn't on the same GO as PlanetTerrain.
            wetness = BiomeWeatherRuntime.Wetness;
            snowCoverage = BiomeWeatherRuntime.EffectiveSnowCover;
            weatherOn = (wetness > 0.02f || snowCoverage > 0.02f) ? 1f : 0f;
        }

        private sealed class CachedBiomeTexSet
        {
            public string TopArrayKey = "planet:biome_top";
            public string UnderArrayKey = "planet:biome_under";
            public Texture2D?[] TopTex = new Texture2D?[8];
            public Texture2D?[] UnderTex = new Texture2D?[MaxBoundUnderBiomes];
            public int[] HasUnder = new int[8];
            public SN.Vector3[] UnderColor = new SN.Vector3[8];
        }

        private static readonly Dictionary<string, CachedBiomeTexSet> s_biomeTexSets = new(StringComparer.Ordinal);

        private static string ComputeBiomeSetKey(Game_Engine.Core.Biome.BiomeDefinition[] biomes)
        {
            var sb = new System.Text.StringBuilder(256);
            int n = Math.Min(8, biomes.Length);
            for (int i = 0; i < n; i++)
            {
                sb.Append(biomes[i].TopTexturePath ?? "");
                sb.Append('|');
                sb.Append(biomes[i].UnderTexturePath ?? "");
                sb.Append(';');
            }
            return sb.ToString();
        }

        private static string ShortStableHash(string s)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= 1099511628211UL;
            }
            return h.ToString("x16");
        }

        private static void BindBiomeTextures(GL gl, ShaderProgram shader, ResourceCache cache,
            Game_Engine.Core.Biome.BiomeDefinition[] biomes)
        {
            if (_boundBiomeTex2D == null)
            {
                _boundBiomeTex2D = new Texture2D?[8];
                _boundBiomeUnderTex2D = new Texture2D?[8];
                _boundBiomePaths = new string[8];
                _boundBiomeUnderPaths = new string[8];
                _cachedTiling = new float[8];
                _cachedUnderTiling = new float[8];
                _cachedBaseColor = new SN.Vector3[8];
                _cachedUnderColor = new SN.Vector3[8];
                _cachedHasUnder = new int[8];
            }

#if XBOX_UWP
            // Console: one biome top+under decode per frame so the first SwapBuffers survives.
            bool pathsChanged = false;
            for (int i = 0; i < 8 && i < biomes.Length; i++)
            {
                if (_boundBiomePaths![i] != biomes[i].TopTexturePath
                    || _boundBiomeUnderPaths![i] != biomes[i].UnderTexturePath)
                { pathsChanged = true; break; }
            }
            if (_biomeTexDirty || pathsChanged)
            {
                if (!_biomeMetaReady || pathsChanged)
                {
                    Log.Info("[BiomeTex] Rebuilding biome texture bindings (staggered)...");
                    for (int i = 0; i < 8; i++)
                    {
                        if (i < biomes.Length)
                        {
                            var b = biomes[i];
                            _boundBiomePaths![i] = b.TopTexturePath;
                            _boundBiomeUnderPaths![i] = b.UnderTexturePath;
                            _cachedTiling![i] = b.TopTiling;
                            _cachedUnderTiling![i] = Math.Max(0.25f, b.UnderTiling);
                            _cachedBaseColor![i] = new SN.Vector3(b.BaseColorR, b.BaseColorG, b.BaseColorB);
                            _cachedUnderColor![i] = new SN.Vector3(
                                Math.Max(b.BaseColorR * 0.6f, 0.12f),
                                Math.Max(b.BaseColorG * 0.5f, 0.1f),
                                Math.Max(b.BaseColorB * 0.5f, 0.1f));
                        }
                        else
                        {
                            _boundBiomePaths![i] = "";
                            _boundBiomeUnderPaths![i] = "";
                            _cachedTiling![i] = 24f;
                            _cachedUnderTiling![i] = 10f;
                            _cachedBaseColor![i] = new SN.Vector3(0.5f);
                            _cachedUnderColor![i] = new SN.Vector3(0.22f);
                        }
                        _boundBiomeTex2D[i] = null;
                        _boundBiomeUnderTex2D![i] = null;
                        _cachedHasUnder![i] = 0;
                    }
                    _biomeLoadCursor = 0;
                    _biomeLoadFrame = -1;
                    _biomeMetaReady = true;
                    _biomeTexDirty = true;
                }

                int biomeCount = Math.Min(8, biomes.Length);
                if (_biomeLoadCursor < biomeCount && _biomeLoadFrame != Time.frameCount)
                {
                    _biomeLoadFrame = Time.frameCount;
                    int i = _biomeLoadCursor;
                    var b = biomes[i];
                    string top = b.TopTexturePath ?? "";
                    string under = i < MaxBoundUnderBiomes ? (b.UnderTexturePath ?? "") : "";
                    bool topReady = top.Length == 0 || s_asyncBiomeTex.ContainsKey(top);
                    bool underReady = under.Length == 0 || s_asyncBiomeTex.ContainsKey(under);
                    if (!topReady) RequestBiomeDecode(top);
                    else if (!underReady) RequestBiomeDecode(under);
                    // Decoding a 1024 image on this thread is the 2 second planet-ground frame.
                    if (topReady && underReady)
                    {
                        _biomeLoadCursor++;
                        if (top.Length > 0 && s_asyncBiomeTex.TryGetValue(top, out var tex2d))
                        {
                            _boundBiomeTex2D[i] = tex2d;
                            if (tex2d != null)
                                Log.Info($"[BiomeTex] Biome[{i}] '{b.Name}': {tex2d.Width}x{tex2d.Height} OK");
                            else
                                Log.Info($"[BiomeTex] Biome[{i}] '{b.Name}': file not found '{top}'");
                        }
                        if (under.Length > 0 && s_asyncBiomeTex.TryGetValue(under, out var underTex) && underTex != null)
                        {
                            _boundBiomeUnderTex2D![i] = underTex;
                            _cachedHasUnder![i] = 1;
                        }
                    }
                }

                if (_biomeLoadCursor >= biomeCount)
                    _biomeTexDirty = false;
            }

            // Unit 0: 8-layer biome top albedo texture array (GL_TEXTURE_2D_ARRAY)
            // Unit 1: 4-layer biome under/cliff albedo texture array (GL_TEXTURE_2D_ARRAY)
            int targetSize = cache.IsESContext ? 512 : 1024;
            var topTextures = new Texture2D?[8];
            for (int i = 0; i < 8; i++)
                topTextures[i] = i < biomes.Length ? _boundBiomeTex2D![i] : null;

            var topArray = cache.GetOrCreateTexture2DArray(
                "planet:biome_top", topTextures, targetSize, 255, 255, 255, 255);
            topArray.Bind(TextureUnit.Texture0);
            shader.SetTexture("uBiomeTexArray", 0);

            var underTextures = new Texture2D?[MaxBoundUnderBiomes];
            for (int i = 0; i < MaxBoundUnderBiomes; i++)
                underTextures[i] = _boundBiomeUnderTex2D![i];

            var underArray = cache.GetOrCreateTexture2DArray(
                "planet:biome_under", underTextures, targetSize, 255, 255, 255, 255);
            underArray.Bind(TextureUnit.Texture1);
            shader.SetTexture("uUnderTexArray", 1);

            for (int i = 0; i < 8; i++)
            {
                float tiling = i < biomes.Length ? Math.Max(0.25f, _cachedTiling![i]) : 24f;
                float underTiling = i < biomes.Length ? Math.Max(0.25f, _cachedUnderTiling![i]) : 10f;
                var baseCol = i < biomes.Length ? _cachedBaseColor![i] : new SN.Vector3(0.5f);
                var underCol = i < biomes.Length ? _cachedUnderColor![i] : new SN.Vector3(0.22f);
                shader.SetFloat(UniformNames.At("uBiomeTiling", i), tiling);
                shader.SetFloat(UniformNames.At("uBiomeUnderTiling", i), underTiling);
                shader.SetVector3(UniformNames.At("uBiomeBaseColor", i), baseCol);
                shader.SetVector3(UniformNames.At("uBiomeUnderColor", i), underCol);
                shader.SetFloat(UniformNames.At("uBiomeHasUnder", i), _cachedHasUnder![i]);
            }
#else
            // Desktop: cache per unique biome-texture signature so multi-planet scenes with different
            // biome graphs build each GL_TEXTURE_2D_ARRAY once instead of thrashing every frame.
            string setKey = ComputeBiomeSetKey(biomes);
            PrefetchBiomeLayerTextures(biomes);
            if (!s_biomeTexSets.TryGetValue(setKey, out var set))
            {
                if (!BiomeDecodesReady(biomes))
                {
                    // Keep the planet drawable from biome colours while the 2K layers decode.
                    _biomeTexDirty = true;
                    BindPendingBiomeTextures(gl, shader, cache, biomes);
                    return;
                }

                string hash = ShortStableHash(setKey);
                set = new CachedBiomeTexSet
                {
                    TopArrayKey = $"planet:biome_top:{hash}",
                    UnderArrayKey = $"planet:biome_under:{hash}"
                };

                Log.Info($"[BiomeTex] Building cached biome texture set ({hash[..8]})...");
                for (int i = 0; i < 8; i++)
                {
                    if (i < biomes.Length)
                    {
                        var b = biomes[i];
                        if (!string.IsNullOrWhiteSpace(b.TopTexturePath)
                            && s_asyncBiomeTex.TryGetValue(b.TopTexturePath, out var tex2d))
                        {
                            set.TopTex[i] = tex2d;
                            if (tex2d != null)
                                Log.Info($"[BiomeTex] Biome[{i}] '{b.Name}': {tex2d.Width}x{tex2d.Height} OK");
                            else
                                Log.Info($"[BiomeTex] Biome[{i}] '{b.Name}': file not found '{b.TopTexturePath}'");
                        }

                        var underCol = new SN.Vector3(
                            Math.Max(b.BaseColorR * 0.6f, 0.12f),
                            Math.Max(b.BaseColorG * 0.5f, 0.1f),
                            Math.Max(b.BaseColorB * 0.5f, 0.1f));
                        if (!string.IsNullOrWhiteSpace(b.UnderTexturePath)
                            && s_asyncBiomeTex.TryGetValue(b.UnderTexturePath, out var underTex)
                            && underTex != null)
                        {
                            if (i < MaxBoundUnderBiomes)
                            {
                                set.UnderTex[i] = underTex;
                                set.HasUnder[i] = 1;
                                Log.Info($"[BiomeTex] Biome[{i}] '{b.Name}' under: {underTex.Width}x{underTex.Height} OK");
                            }
                            else
                            {
                                var pixels = underTex.Rgba;
                                long rSum = 0, gSum = 0, bSum = 0;
                                int step = Math.Max(1, pixels.Length / 256);
                                int samples = 0;
                                for (int px = 0; px < pixels.Length; px += step * 4)
                                {
                                    if (px + 2 < pixels.Length)
                                    {
                                        rSum += pixels[px]; gSum += pixels[px + 1]; bSum += pixels[px + 2];
                                        samples++;
                                    }
                                }
                                if (samples > 0)
                                    underCol = new SN.Vector3(
                                        rSum / (samples * 255f), gSum / (samples * 255f), bSum / (samples * 255f));
                            }
                        }
                        set.UnderColor[i] = underCol;
                    }
                    else
                    {
                        set.UnderColor[i] = new SN.Vector3(0.22f);
                    }
                }

                s_biomeTexSets[setKey] = set;
                _biomeLoadCursor = Math.Min(8, biomes.Length);
                _biomeTexDirty = false;
            }
            else
            {
                _biomeTexDirty = false;
            }

            // Unit 0: 8-layer biome top albedo texture array (GL_TEXTURE_2D_ARRAY)
            // Unit 1: 4-layer biome under/cliff albedo texture array (GL_TEXTURE_2D_ARRAY)
            int targetSize = cache.IsESContext ? 512 : 1024;
            var topArray = cache.GetOrCreateTexture2DArray(
                set.TopArrayKey, set.TopTex, targetSize, 255, 255, 255, 255);
            topArray.Bind(TextureUnit.Texture0);
            shader.SetTexture("uBiomeTexArray", 0);

            var underArray = cache.GetOrCreateTexture2DArray(
                set.UnderArrayKey, set.UnderTex, targetSize, 255, 255, 255, 255);
            underArray.Bind(TextureUnit.Texture1);
            shader.SetTexture("uUnderTexArray", 1);

            for (int i = 0; i < 8; i++)
            {
                bool has = i < biomes.Length;
                float tiling = has ? Math.Max(0.25f, biomes[i].TopTiling) : 24f;
                float underTiling = has ? Math.Max(0.25f, biomes[i].UnderTiling) : 10f;
                var baseCol = has
                    ? new SN.Vector3(biomes[i].BaseColorR, biomes[i].BaseColorG, biomes[i].BaseColorB)
                    : new SN.Vector3(0.5f);
                var underCol = set.UnderColor[i];
                shader.SetFloat(UniformNames.At("uBiomeTiling", i), tiling);
                shader.SetFloat(UniformNames.At("uBiomeUnderTiling", i), underTiling);
                shader.SetVector3(UniformNames.At("uBiomeBaseColor", i), baseCol);
                shader.SetVector3(UniformNames.At("uBiomeUnderColor", i), underCol);
                shader.SetFloat(UniformNames.At("uBiomeHasUnder", i), set.HasUnder[i]);
            }
#endif
        }

        static void BindPendingBiomeTextures(GL gl, ShaderProgram shader, ResourceCache cache,
            Game_Engine.Core.Biome.BiomeDefinition[] biomes)
        {
            var pending = new CachedBiomeTexSet
            {
                TopArrayKey = "planet:biome_top:pending",
                UnderArrayKey = "planet:biome_under:pending"
            };
            for (int i = 0; i < 8; i++)
            {
                pending.UnderColor[i] = new SN.Vector3(0.22f);
                if (i >= biomes.Length) continue;
                var b = biomes[i];
                if (!string.IsNullOrWhiteSpace(b.TopTexturePath)
                    && s_asyncBiomeTex.TryGetValue(b.TopTexturePath, out var tex2d))
                    pending.TopTex[i] = tex2d;
                pending.UnderColor[i] = new SN.Vector3(
                    Math.Max(b.BaseColorR * 0.6f, 0.12f),
                    Math.Max(b.BaseColorG * 0.5f, 0.1f),
                    Math.Max(b.BaseColorB * 0.5f, 0.1f));
                if (i < MaxBoundUnderBiomes
                    && !string.IsNullOrWhiteSpace(b.UnderTexturePath)
                    && s_asyncBiomeTex.TryGetValue(b.UnderTexturePath, out var underTex)
                    && underTex != null)
                {
                    pending.UnderTex[i] = underTex;
                    pending.HasUnder[i] = 1;
                }
            }

            int targetSize = cache.IsESContext ? 512 : 1024;
            var topArray = cache.GetOrCreateTexture2DArray(
                pending.TopArrayKey, pending.TopTex, targetSize, 255, 255, 255, 255);
            topArray.Bind(TextureUnit.Texture0);
            shader.SetTexture("uBiomeTexArray", 0);

            var underArray = cache.GetOrCreateTexture2DArray(
                pending.UnderArrayKey, pending.UnderTex, targetSize, 255, 255, 255, 255);
            underArray.Bind(TextureUnit.Texture1);
            shader.SetTexture("uUnderTexArray", 1);

            for (int i = 0; i < 8; i++)
            {
                bool has = i < biomes.Length;
                float tiling = has ? Math.Max(0.25f, biomes[i].TopTiling) : 24f;
                float underTiling = has ? Math.Max(0.25f, biomes[i].UnderTiling) : 10f;
                var baseCol = has
                    ? new SN.Vector3(biomes[i].BaseColorR, biomes[i].BaseColorG, biomes[i].BaseColorB)
                    : new SN.Vector3(0.5f);
                shader.SetFloat(UniformNames.At("uBiomeTiling", i), tiling);
                shader.SetFloat(UniformNames.At("uBiomeUnderTiling", i), underTiling);
                shader.SetVector3(UniformNames.At("uBiomeBaseColor", i), baseCol);
                shader.SetVector3(UniformNames.At("uBiomeUnderColor", i), pending.UnderColor[i]);
                shader.SetFloat(UniformNames.At("uBiomeHasUnder", i), pending.HasUnder[i]);
            }
        }

        // ==================================================================
        // PLANET WATER rendering
        // ==================================================================

        public static void RenderPlanetWater(
            GL gl,
            ShaderProgram waterShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            PlanetTerrain planet,
            in PlanetAtmosphereRenderParams atmo,
            SN.Vector3 lightDir,
            float diffuseK,
            SN.Vector3 camPos,
            SN.Vector3 planetCenter,
            float seaLevel)
        {
            if (planet.gameObject == null || !planet.IsActiveAndEnabled || !planet.EnableWater)
                return;

            bool camInsideCrust = planet.TrySampleWorldDensity(camPos, out float camDensity) && camDensity <= 0f;

            var waterObj = planet.WaterGO;
            var parentWorld = SceneGraphUtil.AccumulateWorld(planet.gameObject);
            var world = waterObj != null
                ? TransformUtil.WorldFromTransform(waterObj.Transform) * parentWorld
                : parentWorld;
            var resolvedPlanetCenter = new SN.Vector3(world.M41, world.M42, world.M43);
            float sx = new SN.Vector3(world.M11, world.M12, world.M13).Length();
            float sy = new SN.Vector3(world.M21, world.M22, world.M23).Length();
            float sz = new SN.Vector3(world.M31, world.M32, world.M33).Length();
            float radiusScale = MathF.Max(0.0001f, (sx + sy + sz) / 3f);
            float seaLevelWorld = seaLevel * radiusScale;
            float planetRadiusWorld = MathF.Max(1f, atmo.GroundRadius * radiusScale);

            var globals = GlobalUniforms.ForContext(gl);
            globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time);
            globals.UpdateLighting(
                lightDir, diffuseK, SN.Vector3.One, atmo.Ambient,
                lightIsPoint: false, SN.Vector3.Zero, 0f,
                hasShadow: false, SN.Matrix4x4.Identity);

            waterShader.Use();
            waterShader.SetMatrix4("uModel", world);
            waterShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);

            SN.Matrix4x4.Invert(world, out var invWorld);
            waterShader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invWorld));

            waterShader.SetVector3("uPlanetCenter", resolvedPlanetCenter);
            float camDist = (camPos - resolvedPlanetCenter).Length();
            float relief = planet.Config?.MaxSurfaceRelief() ?? 0f;
            bool nearSurface = camDist < planetRadiusWorld + relief + 80f;
            float surfaceAlt = MathF.Max(0f, camDist - seaLevelWorld);
            // Fade vertex wave displacement to 0 at orbital/interplanetary range so coarse
            // LOD-1 water vertices do not bob or randomly tilt normals across distant oceans.
            float farWaveFade = surfaceAlt <= 1200f
                ? 1f
                : surfaceAlt >= 3200f
                    ? 0f
                    : 1f - (surfaceAlt - 1200f) / 2000f;
            farWaveFade *= farWaveFade;
            float waveScale = Math.Clamp(planet.WaterWaveScale, 0f, 3f);
            float waveSpeed = Math.Clamp(planet.WaterWaveSpeed, 0f, 3f);
            float waveAmp = (nearSurface ? 0.08f : 0.4f) * waveScale * farWaveFade;
            float waveSteep = (nearSurface ? 0.08f : 0.25f) * farWaveFade;

            waterShader.SetFloat("uTime", planet.WaterAnimTime);
            waterShader.SetFloat("uWaveAmp1", waveAmp);
            waterShader.SetFloat("uWaveFreq1", 0.6f);
            waterShader.SetFloat("uWaveSteep1", waveSteep);
            waterShader.SetFloat("uWaveAmp2", waveAmp * 0.45f);
            waterShader.SetFloat("uWaveFreq2", 1.2f);
            waterShader.SetFloat("uWaterWaveSpeed", waveSpeed);
            waterShader.SetFloat("uWaterRippleStrength", Math.Clamp(planet.WaterRippleStrength, 0f, 2f));
            waterShader.SetFloat("uWaterRippleScale", Math.Clamp(planet.WaterRippleScale, 0.25f, 4f));
            waterShader.SetFloat("uWaterRoughness", Math.Clamp(planet.WaterRoughness, 0.02f, 0.8f));
            waterShader.SetFloat("uWaterScatterStrength", Math.Clamp(planet.WaterScatterStrength, 0f, 2f));

            var oceanBiome = planet.OceanBiome;
            waterShader.SetVector4("uShallowColor",
                oceanBiome.WaterShallowColorR, oceanBiome.WaterShallowColorG,
                oceanBiome.WaterShallowColorB, 1f);
            waterShader.SetVector4("uDeepColor",
                oceanBiome.WaterDeepColorR, oceanBiome.WaterDeepColorG,
                oceanBiome.WaterDeepColorB, 1f);
            waterShader.SetVector4("uDeepestColor",
                oceanBiome.WaterDeepestColorR, oceanBiome.WaterDeepestColorG,
                oceanBiome.WaterDeepestColorB, 1f);

            int waterBodyCount = 0;
            var waterBodies = planet.Config?.WaterBodies;
            void SetBodyColor(int i, float sr, float sg, float sb, float dr, float dg, float db, float er, float eg, float eb)
            {
                waterShader.SetVector4(UniformNames.At("uBodyShallow", i), sr, sg, sb, 1f);
                waterShader.SetVector4(UniformNames.At("uBodyDeep", i), dr, dg, db, 1f);
                waterShader.SetVector4(UniformNames.At("uBodyDeepest", i), er, eg, eb, 1f);
            }

            for (int i = 0; i < 8; i++)
            {
                SetBodyColor(i,
                    oceanBiome.WaterShallowColorR, oceanBiome.WaterShallowColorG, oceanBiome.WaterShallowColorB,
                    oceanBiome.WaterDeepColorR, oceanBiome.WaterDeepColorG, oceanBiome.WaterDeepColorB,
                    oceanBiome.WaterDeepestColorR, oceanBiome.WaterDeepestColorG, oceanBiome.WaterDeepestColorB);
            }

            if (waterBodies is { Length: > 0 })
            {
                waterBodyCount = 8;
                int n = Math.Min(7, waterBodies.Length);
                for (int i = 0; i < n; i++)
                {
                    var wb = waterBodies[i];
                    SetBodyColor(i,
                        wb.ShallowR, wb.ShallowG, wb.ShallowB,
                        wb.DeepR, wb.DeepG, wb.DeepB,
                        wb.DeepestR, wb.DeepestG, wb.DeepestB);
                }
                SetBodyColor(6, 1.00f, 0.55f, 0.10f, 0.82f, 0.16f, 0.03f, 0.20f, 0.03f, 0.01f);
                SetBodyColor(7, 0.16f, 0.48f, 0.50f, 0.05f, 0.22f, 0.30f, 0.03f, 0.12f, 0.20f);
            }
            waterShader.SetInt("uWaterBodyCount", waterBodyCount);

            waterShader.SetVector3("uPlanetCenter", resolvedPlanetCenter);
            waterShader.SetFloat("uSeaLevel", seaLevelWorld);
            waterShader.SetFloat("uDepthRange", oceanBiome.WaterDepthColorRange);
            waterShader.SetFloat("uShorelineThreshold", 0.35f);
            waterShader.SetFloat("uShorelineSoftness", 0.18f);
            waterShader.SetFloat("uShoreBiomeBlend", 0.35f);

            int biomeColorCount = 0;
            var biomes = planet.Config?.Biomes;
            if (biomes != null)
            {
                biomeColorCount = Math.Min(8, biomes.Length);
                for (int i = 0; i < biomeColorCount; i++)
                {
                    var b = biomes[i];
                    waterShader.SetVector3(UniformNames.At("uBiomeBaseColor", i),
                        new SN.Vector3(b.BaseColorR, b.BaseColorG, b.BaseColorB));
                }
            }
            waterShader.SetInt("uBiomeColorCount", biomeColorCount);

            waterShader.SetFloat("uFresnelPower", Math.Clamp(planet.WaterFresnelPower, 1f, 8f));
            waterShader.SetFloat("uReflectivity", Math.Clamp(planet.WaterReflectivity, 0f, 1.5f));
            waterShader.SetFloat("uTransparency", Math.Clamp(planet.WaterTransparency, 0.15f, 1f));

            waterShader.SetVector3("uSkyColor", atmo.SkyTint);
            waterShader.SetInt("uAtmoEnabled", atmo.Enabled ? 1 : 0);
            waterShader.SetVector3("uAtmoSunDir", atmo.SunDir);
            waterShader.SetFloat("uAtmoSunIntensity", atmo.SunIntensity);
            waterShader.SetFloat("uAtmoBlend", atmo.AtmosphereBlend);
            waterShader.SetFloat("uAtmoRayleigh", atmo.RayleighStrength);
            waterShader.SetFloat("uAtmoMie", atmo.MieStrength);
            waterShader.SetFloat("uAtmoDensityFalloff", atmo.DensityFalloff);
            waterShader.SetFloat("uAtmoHorizonBlend", atmo.HorizonBlend);
            waterShader.SetFloat("uAtmoSunsetBoost", atmo.SunsetBoost);
            waterShader.SetFloat("uAtmoHeight", atmo.AtmosphereHeight);
            waterShader.SetVector3("uAtmoZenithTint", atmo.ZenithTint);
            waterShader.SetVector3("uAtmoHorizonTint", atmo.HorizonTint);
            waterShader.SetFloat("uPlanetRadius", planetRadiusWorld);

            waterShader.SetInt("uHasWaterNormalMap", 0);
            waterShader.SetInt("uHasWaterTexture", 0);
            waterShader.SetInt("uFoamEnabled", planet.WaterFoamEnabled ? 1 : 0);
            waterShader.SetFloat("uFoamThreshold", Math.Clamp(planet.WaterFoamThreshold, 0.05f, 1f));
            waterShader.SetFloat("uFoamIntensity", Math.Clamp(planet.WaterFoamIntensity, 0f, 2f));
            var fc = planet.WaterFoamColor;
            waterShader.SetVector4("uFoamColor", fc.X, fc.Y, fc.Z, 1.0f);

            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Lequal);
            gl.DepthMask(false);
            gl.Enable(EnableCap.Blend);
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            // Only disable backface culling near or under the water surface (swimming / caves).
            // From orbit or another planet, backface culling keeps far-side faces out.
            if (camInsideCrust || camDist <= seaLevelWorld + 40f)
                gl.Disable(EnableCap.CullFace);
            else
            {
                gl.Enable(EnableCap.CullFace);
                gl.CullFace(TriangleFace.Back);
            }

            var leaves = planet.ChunkManager?.GetRenderableLeaves();
            int chunkWaterDrawn = 0;
            if (leaves != null)
            {
                // Always prefer chunk patches when they exist. The PlanetWater
                // GameObject is a full sea-level sphere — Scene view draws it as
                // water over grassland/forest the moment the camera is "orbit".
                waterShader.SetMatrix4("uModel", parentWorld);
                SN.Matrix4x4.Invert(parentWorld, out var invParent);
                waterShader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invParent));

                ExtractFrustumPlanes(view * proj, out var waterFrustum);
                float waterScale = MaxAxisScale(in parentWorld);
                float waterOccluder = camInsideCrust ? 0f : planetRadiusWorld * PlanetVisibility.OccluderScale;
                for (int i = 0; i < leaves.Count; i++)
                {
                    var leaf = leaves[i];
                    var waterMesh = leaf.GeneratedWaterMesh;
                    if (waterMesh == null) continue;

                    // A culled patch still counts: the far sphere below only stands in when there are no patches.
                    chunkWaterDrawn++;
                    if (ChunkVisible(waterMesh, in parentWorld, waterScale, waterFrustum, camPos, resolvedPlanetCenter, waterOccluder, out _))
                        cache.GetMesh(waterMesh).Draw();
                }
            }

            // Far-orbit silhouette only. Never a fallback for missing shoreline.
            if (!camInsideCrust && !nearSurface && chunkWaterDrawn == 0
                && camDist > planetRadiusWorld * 1.6f)
            {
                var mf = waterObj?.Behaviors.OfType<MeshFilter>().FirstOrDefault();
                if (mf?.Mesh != null)
                {
                    waterShader.SetMatrix4("uModel", world);
                    SN.Matrix4x4.Invert(world, out var invOrbit);
                    waterShader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(invOrbit));
                    cache.GetMesh(mf.Mesh).Draw();
                }
            }

            gl.DepthFunc(DepthFunction.Less);
            gl.DepthMask(true);
            gl.Enable(EnableCap.CullFace);
            gl.Disable(EnableCap.Blend);
        }

        /// <summary>
        /// Draw waterfalls after planet water: each <see cref="PlanetWaterfallSheet"/>'s water
        /// first, then the mist that hangs in front of it. Both use the <c>PlanetWaterfall</c> shader.
        /// </summary>
        public static void RenderPlanetWaterfalls(
            GL gl,
            ShaderProgram waterfallShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            SN.Vector3 camPos,
            SN.Vector3 lightDir,
            float lightIntensity,
            float ambient,
            SN.Vector3 skyTint)
        {
            var sheets = PlanetWaterfallSheet.Active;
            if (sheets.Count == 0) return;

            GlobalUniforms.ForContext(gl).UpdateFrame(in view, in proj, camPos, WindSystem.Time);
            waterfallShader.Use();
            if (!waterfallShader.HasLightingUniformBlock)
            {
                waterfallShader.SetVector3("uLightDir", lightDir);
                waterfallShader.SetFloat("uDiffuseK", lightIntensity);
                waterfallShader.SetFloat("uAmbient", ambient);
            }
            waterfallShader.SetFloat("uTime", WindSystem.Time);
            waterfallShader.SetVector3("uSkyTint", skyTint);
            waterfallShader.SetInt("uHdrOutput", HdrOutputActive ? 1 : 0);

            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Lequal);
            gl.DepthMask(false);
            gl.Enable(EnableCap.Blend);
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            gl.Disable(EnableCap.CullFace);

            // Pass 0 is the water, pass 1 the mist puffs.
            for (int pass = 0; pass < 2; pass++)
            {
                waterfallShader.SetInt("uMode", pass);
                for (int i = 0; i < sheets.Count; i++)
                {
                    var sheet = sheets[i];
                    var go = sheet?.gameObject;
                    // An object unhooked from the planet stays "active" with no parent. It must
                    // not go on drawing where it used to be.
                    if (sheet == null || go == null || go.Parent == null || !sheet.IsActiveAndEnabled) continue;
                    // Meshes are built when the fall is placed, never here: rebuilding per
                    // frame uploaded a new GPU mesh per sheet per view, every frame.
                    var mesh = pass == 0 ? sheet.Mesh : sheet.MistMesh;
                    if (mesh == null) continue;

                    var world = SceneGraphUtil.AccumulateWorld(go);
                    waterfallShader.SetMatrix4("uModel", world);
                    if (SN.Matrix4x4.Invert(world, out var inv))
                        waterfallShader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Transpose(inv));
                    else
                        waterfallShader.SetMatrix4("uNormalMatrix", SN.Matrix4x4.Identity);

                    waterfallShader.SetFloat("uFlowSpeed", Math.Clamp(sheet.FlowSpeed, 0.05f, 4f));
                    waterfallShader.SetFloat("uOpacity", Math.Clamp(sheet.Opacity, 0.05f, 1f));
                    var wc = sheet.WaterColor;
                    waterfallShader.SetVector4("uWaterColor", wc.X, wc.Y, wc.Z, wc.W);
                    var fc = sheet.FoamColor;
                    waterfallShader.SetVector4("uFoamColor", fc.X, fc.Y, fc.Z, fc.W);

                    cache.GetMesh(mesh).Draw();
                }
            }

            gl.DepthFunc(DepthFunction.Less);
            gl.DepthMask(true);
            gl.Enable(EnableCap.CullFace);
            gl.Disable(EnableCap.Blend);
        }

        private static Mesh? s_planetCloudShellMesh;

        public static void RenderPlanetClouds(
            GL gl,
            ShaderProgram cloudShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            PlanetTerrain planet,
            in PlanetAtmosphereRenderParams atmo,
            SN.Vector3 camPos,
            SN.Vector3 planetCenter,
            float timeSec)
        {
            if (SkipPlanetAtmosphereClouds) return;
            if (!atmo.Enabled || !atmo.CloudsEnabled || atmo.CloudDensity <= 0.001f || atmo.CloudCoverage <= 0.001f
                || planet.gameObject == null || !planet.IsActiveAndEnabled || planet.Config == null)
                return;

            GlobalUniforms.ForContext(gl).UpdateFrame(in view, in proj, camPos, timeSec);

            float cloudTopHeight = Math.Max(atmo.CloudBaseHeight + 1.0f, atmo.CloudTopHeight);
            float camDist = (camPos - planetCenter).Length();
            bool cameraInsideShell = XboxRenderingRuntime.CameraInsidePlanetSkyShell(
                camDist, atmo.GroundRadius, cloudTopHeight);

            cloudShader.Use();
            cloudShader.SetVector3("uPlanetCenter", planetCenter);
            cloudShader.SetFloat("uPlanetRadius", atmo.GroundRadius);
            cloudShader.SetFloat("uCloudBaseHeight", atmo.CloudBaseHeight);
            cloudShader.SetFloat("uCloudTopHeight", cloudTopHeight);
            cloudShader.SetFloat("uCloudCoverage", atmo.CloudCoverage);
            cloudShader.SetFloat("uCloudDensity", atmo.CloudDensity);
            cloudShader.SetFloat("uCloudScale", atmo.CloudScale);
            cloudShader.SetFloat("uCloudDetail", atmo.CloudDetail);
            cloudShader.SetFloat("uCloudSpeed", atmo.CloudSpeed);
            cloudShader.SetFloat("uCloudSoftness", atmo.CloudSoftness);
            cloudShader.SetFloat("uCloudLightResponse", atmo.CloudLightResponse);
            cloudShader.SetFloat("uCloudSilverLining", atmo.CloudSilverLining);
            cloudShader.SetVector3("uCloudColor", atmo.CloudColor);
            cloudShader.SetVector3("uCloudShadowColor", atmo.CloudShadowColor);
            cloudShader.SetInt("uCloudStepCount", atmo.CloudStepCount);
            cloudShader.SetVector3("uSunDir", atmo.SunDir);
            cloudShader.SetFloat("uSunIntensity", atmo.SunIntensity);
            cloudShader.SetVector3("uSkyTint", atmo.SkyTint);
            cloudShader.SetFloat("uTime", timeSec);
            CloudNoiseTexture.Bind(gl, cache, TextureUnit.Texture0);
            cloudShader.SetTexture("uCloudNoiseTex", 0);

            s_planetCloudShellMesh ??= Mesh.CreateUvSphere(48, 28, 1.0f);
            cloudShader.SetMatrix4("uModel", SN.Matrix4x4.CreateTranslation(planetCenter));

            gl.Enable(EnableCap.Blend);
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            gl.DepthMask(false);
            // Inside or below the cloud shell: draw back faces (sky dome).
            // Outside in orbit: draw front faces (so depth test passes in front of the planet).
            // Xbox draws both sides while inside so a dropped cull band cannot punch a sky hole.
            BindPlanetSkyShellRaster(gl, cameraInsideShell);

            var gpuMesh = cache.GetMesh(s_planetCloudShellMesh);
            gpuMesh.Draw();

            gl.CullFace(TriangleFace.Back);
            gl.Enable(EnableCap.CullFace);
            gl.DepthMask(true);
            gl.Disable(EnableCap.Blend);
        }

        /// <summary>
        /// Raster state for the planet atmosphere/cloud sphere. Desktop keeps one-sided cull
        /// (back faces from inside, front faces from orbit). Xbox draws both sides while the
        /// camera is inside so a dropped cull band cannot leave a faceted sky window.
        /// </summary>
        static void BindPlanetSkyShellRaster(GL gl, bool cameraInsideShell)
        {
            gl.FrontFace(FrontFaceDirection.Ccw);
            if (XboxRenderingRuntime.PlanetSkyShellDrawBothSides(cameraInsideShell))
            {
                gl.Disable(EnableCap.CullFace);
                return;
            }
            gl.Enable(EnableCap.CullFace);
            gl.CullFace(cameraInsideShell ? TriangleFace.Front : TriangleFace.Back);
        }

        /// <summary>View steps of the atmosphere: the component's sample count, fewer on the lower quality levels.</summary>
        internal static int AtmosphereSteps(int sampleCount, QualityLevel level)
        {
            int limit = level switch { QualityLevel.Low => 4, QualityLevel.Medium => 6, QualityLevel.High => 8, _ => 12 };
            return Math.Clamp(sampleCount, 3, limit);
        }

        public static void RenderPlanetAtmosphere(
            GL gl,
            ShaderProgram atmoShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            PlanetTerrain planet,
            in PlanetAtmosphereRenderParams atmo,
            SN.Vector3 camPos,
            SN.Vector3 planetCenter)
        {
            if (SkipPlanetAtmosphereClouds) return;
            if (!atmo.Enabled || planet.gameObject == null || !planet.IsActiveAndEnabled || planet.Config == null)
                return;

            GlobalUniforms.ForContext(gl).UpdateFrame(in view, in proj, camPos, WindSystem.Time);

            atmoShader.Use();
            atmoShader.SetVector3("uPlanetCenter", planetCenter);
            atmoShader.SetFloat("uPlanetRadius", atmo.GroundRadius);
            atmoShader.SetFloat("uAtmosphereHeight", atmo.AtmosphereHeight);
            atmoShader.SetVector3("uSunDir", atmo.SunDir);
            atmoShader.SetFloat("uSunIntensity", atmo.SunIntensity);
            atmoShader.SetFloat("uAtmoBlend", atmo.AtmosphereBlend);
            atmoShader.SetFloat("uRayleighStrength", atmo.RayleighStrength);
            atmoShader.SetFloat("uMieStrength", atmo.MieStrength);
            atmoShader.SetFloat("uDensityFalloff", atmo.DensityFalloff);
            atmoShader.SetFloat("uHorizonBlend", atmo.HorizonBlend);
            atmoShader.SetFloat("uSunsetBoost", atmo.SunsetBoost);
            atmoShader.SetVector3("uZenithTint", atmo.ZenithTint);
            atmoShader.SetVector3("uHorizonTint", atmo.HorizonTint);

            // Haze shell first (no aurora). Curtains draw on a second shell at AuroraAltitude.
            var atmoComp = planet.Atmosphere;
            bool auroraOn = atmoComp != null && atmoComp.EnableAurora && atmoComp.AuroraIntensity > 0.001f;
            atmoShader.SetFloat("uAuroraOnlyPass", 0f);
            atmoShader.SetFloat("uAuroraEnabled", 0f);
            atmoShader.SetFloat("uAuroraMinLat", 0.68f);
            atmoShader.SetFloat("uAuroraIntensity", 0f);
            atmoShader.SetFloat("uAuroraSpeed", 0.35f);
            atmoShader.SetFloat("uAuroraScale", 4.5f);
            atmoShader.SetVector3("uAuroraColorA", new SN.Vector3(0.15f, 0.95f, 0.55f));
            atmoShader.SetVector3("uAuroraColorB", new SN.Vector3(0.45f, 0.25f, 0.95f));

            atmoShader.SetInt("uAtmoSteps", AtmosphereSteps(atmo.SampleCount, ProjectQualitySettings.Current.Level));

            gl.Enable(EnableCap.Blend);
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            gl.DepthMask(false);

            // One face of the shell per pixel: the far side from within it (sky), the near side from space
            // (haze over the planet). The shader finds the ray through the air itself.
            s_planetCloudShellMesh ??= Mesh.CreateUvSphere(48, 28, 1.0f);
            atmoShader.SetMatrix4("uModel", SN.Matrix4x4.CreateTranslation(planetCenter));
            bool insideAir = XboxRenderingRuntime.CameraInsidePlanetSkyShell(
                (camPos - planetCenter).Length(), atmo.GroundRadius, atmo.AtmosphereHeight);
            BindPlanetSkyShellRaster(gl, insideAir);
            var gpuMesh = cache.GetMesh(s_planetCloudShellMesh);
            gpuMesh.Draw();
            gl.CullFace(TriangleFace.Back);
            gl.Disable(EnableCap.CullFace);

            if (auroraOn && atmoComp != null)
            {
                // Curtain shell = GroundRadius + altitude. Keep above haze + ~3% of planet radius
                // so mountains / scaled worlds do not bury the ribbons in the crust.
                float groundR = MathF.Max(1f, atmo.GroundRadius);
                float auroraAlt = MathF.Max(10f, atmoComp.AuroraAltitude);
                float minClear = MathF.Max(atmo.AtmosphereHeight + 40f, groundR * 0.03f);
                if (auroraAlt < minClear)
                    auroraAlt = minClear;

                atmoShader.SetFloat("uPlanetRadius", groundR);
                atmoShader.SetFloat("uAtmosphereHeight", auroraAlt);
                atmoShader.SetFloat("uAuroraOnlyPass", 1f);
                atmoShader.SetFloat("uAuroraEnabled", 1f);
                atmoShader.SetFloat("uAuroraMinLat", Math.Clamp(atmoComp.AuroraMinLatitude, 0f, 0.98f));
                atmoShader.SetFloat("uAuroraIntensity", Math.Clamp(atmoComp.AuroraIntensity, 0f, 2f));
                atmoShader.SetFloat("uAuroraSpeed", MathF.Max(0.01f, atmoComp.AuroraSpeed));
                atmoShader.SetFloat("uAuroraScale", MathF.Max(0.5f, atmoComp.AuroraCurtainScale));
                atmoShader.SetVector3("uAuroraColorA", new SN.Vector3(atmoComp.AuroraColorAR, atmoComp.AuroraColorAG, atmoComp.AuroraColorAB));
                atmoShader.SetVector3("uAuroraColorB", new SN.Vector3(atmoComp.AuroraColorBR, atmoComp.AuroraColorBG, atmoComp.AuroraColorBB));

                // Additive nightside glow; depth test on so dayside crust still occludes.
                gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One);
                gpuMesh.Draw();
            }

            gl.DepthMask(true);
            gl.Enable(EnableCap.CullFace);
            gl.Disable(EnableCap.Blend);
        }

        static Mesh? s_planetRingQuadMesh;

        static Mesh GetOrCreatePlanetRingQuadMesh()
        {
            if (s_planetRingQuadMesh != null) return s_planetRingQuadMesh;
            var verts = new[]
            {
                new SN.Vector3(-1f, 0f, -1f),
                new SN.Vector3( 1f, 0f, -1f),
                new SN.Vector3( 1f, 0f,  1f),
                new SN.Vector3(-1f, 0f,  1f),
            };
            var tri = new[] { 0, 1, 2, 0, 2, 3 };
            s_planetRingQuadMesh = new Mesh(verts, Array.Empty<int>(), tri);
            return s_planetRingQuadMesh;
        }

        public static void RenderPlanetRings(
            GL gl,
            ShaderProgram ringShader,
            ResourceCache cache,
            in SN.Matrix4x4 view,
            in SN.Matrix4x4 proj,
            PlanetTerrain planet,
            in PlanetAtmosphereRenderParams atmo,
            SN.Vector3 camPos,
            SN.Vector3 planetCenter)
        {
            if (SkipPlanetAtmosphereClouds) return;
            if (planet.gameObject == null || !planet.IsActiveAndEnabled || planet.Config == null)
                return;

            var atmoComp = planet.Atmosphere;
            if (atmoComp == null || !atmoComp.EnableRings || atmoComp.RingOpacity <= 0.005f)
                return;

            float planetR = MathF.Max(1f, planet.Config.EffectiveWorldRadius);
            float innerMul = MathF.Max(1.02f, atmoComp.RingInnerRadiusMul);
            float outerMul = MathF.Max(innerMul + 0.08f, atmoComp.RingOuterRadiusMul);
            float outerR = planetR * outerMul;
            float innerFrac = Math.Clamp(innerMul / outerMul, 0.05f, 0.95f);

            GlobalUniforms.ForContext(gl).UpdateFrame(in view, in proj, camPos, WindSystem.Time);

            float tiltRad = atmoComp.RingTiltDeg * (MathF.PI / 180f);
            float rollRad = atmoComp.RingRollDeg * (MathF.PI / 180f);
            var model = SN.Matrix4x4.CreateScale(outerR, 1f, outerR)
                      * SN.Matrix4x4.CreateRotationX(tiltRad)
                      * SN.Matrix4x4.CreateRotationZ(rollRad)
                      * SN.Matrix4x4.CreateTranslation(planetCenter);

            ringShader.Use();
            ringShader.SetMatrix4("uModel", model);
            ringShader.SetVector3("uPlanetCenter", planetCenter);
            ringShader.SetFloat("uPlanetRadius", planetR);
            ringShader.SetFloat("uInnerFrac", innerFrac);
            ringShader.SetFloat("uBandFrequency", MathF.Max(1f, atmoComp.RingBandFrequency));
            ringShader.SetFloat("uOpacity", Math.Clamp(atmoComp.RingOpacity, 0f, 1f));
            ringShader.SetVector3("uRingColor", new SN.Vector3(atmoComp.RingColorR, atmoComp.RingColorG, atmoComp.RingColorB));
            ringShader.SetVector3("uSunDir", atmo.SunDir);
            ringShader.SetFloat("uSunIntensity", atmo.SunIntensity);

            gl.Enable(EnableCap.Blend);
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            gl.Disable(EnableCap.CullFace);
            gl.DepthMask(false);

            var gpuMesh = cache.GetMesh(GetOrCreatePlanetRingQuadMesh());
            gpuMesh.Draw();

            gl.DepthMask(true);
            gl.Enable(EnableCap.CullFace);
            gl.Disable(EnableCap.Blend);
        }
    }
}
