#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.UI
{
    /// <summary>
    /// Batched UI renderer. Walks Canvas hierarchies, collects quads from UIElements,
    /// and issues draw calls with the UI shader. One instance per GL context.
    /// </summary>
    public sealed class CanvasRenderer : IDisposable
    {
        private readonly GL _gl;
        private readonly ShaderLibrary _shaders;
        private ShaderProgram? _uiShader;
        private ShaderProgram? _textShader;
        private long _seenReloadGen;
        private uint _vao;
        private uint _vbo;
        private uint _ebo;

        // White 1x1 fallback texture
        private uint _whiteTexture;

        // Dynamic vertex buffer
        private readonly List<UIVertex> _vertices = new(1024);
        private readonly List<uint> _indices = new(2048);
        private readonly List<DrawBatch> _batches = new(32);
        private readonly List<Canvas> _sortedCanvases = new(8);
        private readonly List<RectTransform.Rect> _clipStack = new(4);
        private int _vboCapacityBytes;
        private int _eboCapacityBytes;

        // Growable font atlases are uploaded here (not via ResourceCache) so new glyphs re-upload the texture.
        private readonly Dictionary<DynamicFontAtlas, (GPUTexture Gpu, Texture2D Tex, int Revision)> _dynamicAtlases = new();
        private Texture2D? _lastTexture;
        private uint _lastTextureHandle;

        /// <summary>Per-vertex layout: pos(2) + uv(2) + color(4) = 32 bytes.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct UIVertex
        {
            public float PosX, PosY;
            public float UvX, UvY;
            public float R, G, B, A;
        }

        /// <summary>One draw call — a contiguous range of indices sharing a texture.</summary>
        private struct DrawBatch
        {
            public uint TextureHandle;
            public int IndexOffset;
            public int IndexCount;
            public bool IsSDF; // true for SDF text rendering
        }

        public CanvasRenderer(GL gl, bool isES)
            : this(gl, ShaderLibrary.GetOrCreate(gl, isES))
        {
        }

        public CanvasRenderer(GL gl, ShaderLibrary shaders)
        {
            _gl = gl;
            _shaders = shaders;

            // Compile shaders via ShaderLibrary
            _uiShader = _shaders.GetBuiltin(ShaderSources.Paths.UIVert, ShaderSources.Paths.UIFrag);
            _textShader = _shaders.GetBuiltin(ShaderSources.Paths.UIVert, ShaderSources.Paths.UITextFrag);
            _seenReloadGen = _shaders.ReloadGeneration;

            // Create VAO/VBO/EBO
            _vao = _gl.GenVertexArray();
            _vbo = _gl.GenBuffer();
            _ebo = _gl.GenBuffer();

            _gl.BindVertexArray(_vao);

            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ebo);

            uint stride = (uint)Marshal.SizeOf<UIVertex>(); // 32 bytes

            // location 0: aPos (vec2)
            _gl.EnableVertexAttribArray(0);
            unsafe { _gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, stride, (void*)0); }

            // location 1: aUV (vec2)
            _gl.EnableVertexAttribArray(1);
            unsafe { _gl.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, stride, (void*)(2 * sizeof(float))); }

            // location 2: aColor (vec4)
            _gl.EnableVertexAttribArray(2);
            unsafe { _gl.VertexAttribPointer(2, 4, VertexAttribPointerType.Float, false, stride, (void*)(4 * sizeof(float))); }

            GlVertexArray.Unbind(_gl);

            // 1x1 white texture for solid-color quads
            _whiteTexture = _gl.GenTexture();
            _gl.BindTexture(TextureTarget.Texture2D, _whiteTexture);
            unsafe
            {
                byte[] white = { 255, 255, 255, 255 };
                fixed (byte* ptr = white)
                {
                    _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8,
                        1, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
                }
            }
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            _gl.BindTexture(TextureTarget.Texture2D, 0);
        }

        /// <summary>
        /// Render all active screen-space overlay canvases.
        /// Call after post-processing, with the default framebuffer bound.
        /// </summary>
        public void RenderOverlays(float viewportWidth, float viewportHeight, ResourceCache cache)
        {
            DynamicFontAtlas.FlushAllPending();
            if (Canvas.All.Count == 0) return;

            // Sort canvases by SortOrder (low to high) without per-frame LINQ allocations
            _sortedCanvases.Clear();
            var allCanvases = Canvas.All;
            for (int i = 0; i < allCanvases.Count; i++)
            {
                var c = allCanvases[i];
                if (c.IsActiveAndEnabled && c.IsScreenSpace)
                    _sortedCanvases.Add(c);
            }
            if (_sortedCanvases.Count == 0) return;
            if (_sortedCanvases.Count > 1)
                _sortedCanvases.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));

            // Orthographic projection: (0,0) = bottom-left, (viewportW, viewportH) = top-right
            var proj = SN.Matrix4x4.CreateOrthographicOffCenter(
                0f, viewportWidth, 0f, viewportHeight, -1f, 1f);

            // GL state for UI rendering
            _gl.Disable(EnableCap.DepthTest);
            _gl.Enable(EnableCap.Blend);
            _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            _gl.Disable(EnableCap.CullFace);

            for (int i = 0; i < _sortedCanvases.Count; i++)
            {
                var canvas = _sortedCanvases[i];
                var canvasRect = canvas.GetCanvasRect(viewportWidth, viewportHeight);
                float scaleFactor = canvas.GetScaleFactor(viewportWidth, viewportHeight);

                // Build MVP: canvas-space -> screen-space -> clip-space
                var scaleMatrix = SN.Matrix4x4.CreateScale(scaleFactor, scaleFactor, 1f);
                var mvp = scaleMatrix * proj;

                BuildBatches(canvas, in canvasRect, cache);
                FlushBatches(in mvp);
            }

            // Restore GL state
            _gl.Enable(EnableCap.DepthTest);
            _gl.Disable(EnableCap.Blend);
        }

        /// <summary>
        /// Render a single world-space canvas. Called during the transparent pass.
        /// </summary>
        public void RenderWorldCanvas(Canvas canvas, in SN.Matrix4x4 viewProj, ResourceCache cache)
        {
            if (!canvas.IsActiveAndEnabled || canvas.RenderMode != CanvasRenderMode.WorldSpace) return;
            DynamicFontAtlas.FlushAllPending();

            var go = canvas.gameObject;
            if (go == null) return;

            var tr = go.Transform;
            float worldW = canvas.WorldSizeX;
            float worldH = canvas.WorldSizeY;

            // Canvas rect in local canvas coordinates (pixels mapped to world units)
            float canvasPixelsW = canvas.ReferenceResolutionX;
            float canvasPixelsH = canvas.ReferenceResolutionY;
            var canvasRect = new RectTransform.Rect(0, 0, canvasPixelsW, canvasPixelsH);

            // Model matrix: position + rotation of the GameObject, scaled so canvas pixels map to world units
            float scaleX = worldW / canvasPixelsW;
            float scaleY = worldH / canvasPixelsH;

            static float Deg2Rad(double d) => (float)(Math.PI / 180.0 * d);
            var model = SN.Matrix4x4.CreateScale(scaleX, scaleY, 1f)
                      * SN.Matrix4x4.CreateFromYawPitchRoll(
                            Deg2Rad(tr.Rotation.Y), Deg2Rad(tr.Rotation.X), Deg2Rad(tr.Rotation.Z))
                      * SN.Matrix4x4.CreateTranslation(
                            (float)tr.Position.X, (float)tr.Position.Y, (float)tr.Position.Z);

            var mvp = model * viewProj;

            // GL state
            _gl.Enable(EnableCap.Blend);
            _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            _gl.Disable(EnableCap.CullFace);

            BuildBatches(canvas, in canvasRect, cache);
            FlushBatches(in mvp);

            _gl.Enable(EnableCap.CullFace);
        }

        // ── Batch building ──

        private uint RememberTexture(Texture2D tex, uint handle)
        {
            _lastTexture = tex;
            _lastTextureHandle = handle;
            return handle;
        }

        private uint GetDynamicAtlasHandle(DynamicFontAtlas atlas)
        {
            var tex = atlas.Texture;
            if (tex == null) return _whiteTexture;
            int rev = atlas.Revision;
            if (_dynamicAtlases.TryGetValue(atlas, out var entry))
            {
                if (ReferenceEquals(entry.Tex, tex) && entry.Revision == rev)
                    return entry.Gpu.Handle;
                entry.Gpu.Upload(tex);
                _dynamicAtlases[atlas] = (entry.Gpu, tex, rev);
                return entry.Gpu.Handle;
            }
            var gpu = new GPUTexture(_gl);
            gpu.Upload(tex);
            _dynamicAtlases[atlas] = (gpu, tex, rev);
            return gpu.Handle;
        }

        private void BuildBatches(Canvas canvas, in RectTransform.Rect canvasRect, ResourceCache cache)
        {
            _lastTexture = null;
            _lastTextureHandle = 0;
            _vertices.Clear();
            _indices.Clear();
            _batches.Clear();
            _clipStack.Clear();

            var go = canvas.gameObject;
            if (go == null) return;

            // Traverse children depth-first (sibling order = draw order)
            GatherElements(go, in canvasRect, cache);
        }

        private void GatherElements(GameObject go, in RectTransform.Rect canvasRect, ResourceCache cache)
        {
            if (!go.Enabled) return;

            UIScrollView? scroll = null;
            foreach (var b in go.Behaviors.Each())
            {
                if (b is UIScrollView sv && sv.Enabled)
                    scroll = sv;
            }

            bool pushed = false;
            if (scroll != null)
            {
                RectTransform? srt = null;
                foreach (var b in go.Behaviors.Each())
                    if (b is RectTransform found) { srt = found; break; }
                if (srt != null)
                {
                    var clip = srt.GetWorldRect(in canvasRect);
                    if (_clipStack.Count > 0)
                        clip = Intersect(_clipStack[^1], clip);
                    _clipStack.Add(clip);
                    pushed = true;
                }
            }

            // Collect UI element from this object
            foreach (var b in go.Behaviors.Each())
            {
                if (b is UIElement element && element.Enabled)
                {
                    EmitElement(element, in canvasRect, cache);
                }
            }

            // Recurse into children
            foreach (var child in go.Children.Each())
            {
                GatherElements(child, in canvasRect, cache);
            }

            if (pushed)
                _clipStack.RemoveAt(_clipStack.Count - 1);
        }

        static RectTransform.Rect Intersect(in RectTransform.Rect a, in RectTransform.Rect b)
        {
            float x0 = Math.Max(a.X, b.X);
            float y0 = Math.Max(a.Y, b.Y);
            float x1 = Math.Min(a.X + a.Width, b.X + b.Width);
            float y1 = Math.Min(a.Y + a.Height, b.Y + b.Height);
            return new RectTransform.Rect(x0, y0, Math.Max(0f, x1 - x0), Math.Max(0f, y1 - y0));
        }

        private void EmitElement(UIElement element, in RectTransform.Rect canvasRect, ResourceCache cache)
        {
            RectTransform? rt = null;
            var behaviors = element.gameObject?.Behaviors;
            if (behaviors != null)
            {
                for (int i = 0; i < behaviors.Count; i++)
                {
                    if (behaviors[i] is RectTransform found)
                    {
                        rt = found;
                        break;
                    }
                }
            }
            if (rt == null) return;

            var rect = rt.GetWorldRect(in canvasRect);

            element.AdvanceOpacityTransition(Core.Time.unscaledDeltaTime);

            // Ask the element for its draw data
            var drawData = element.GetDrawData(in rect);
            if (drawData.QuadCount == 0) return;

            for (int q = 0; q < drawData.QuadCount; q++)
            {
                var quad = drawData.Quads[q];
                if (_clipStack.Count > 0 && !ClipQuad(ref quad, _clipStack[^1]))
                    continue;

                // Resolve Texture2D -> GPU handle via ResourceCache
                uint texHandle;
                if (quad.Texture != null && ReferenceEquals(quad.Texture, _lastTexture))
                    texHandle = _lastTextureHandle;
                else if (quad.Texture != null && DynamicFontAtlas.TryGet(quad.Texture, out var atlas))
                    texHandle = RememberTexture(quad.Texture, GetDynamicAtlasHandle(atlas));
                else if (quad.Texture != null && cache != null)
                    texHandle = RememberTexture(quad.Texture, cache.GetTexture(quad.Texture).Handle);
                else if (quad.TextureHandle != 0)
                    texHandle = quad.TextureHandle;
                else
                    texHandle = _whiteTexture;
                bool isSDF = quad.IsSDF;

                // Try to merge with the last batch
                if (_batches.Count > 0)
                {
                    var last = _batches[^1];
                    if (last.TextureHandle == texHandle && last.IsSDF == isSDF)
                    {
                        // Extend the last batch
                        var updatedLast = last;
                        updatedLast.IndexCount += 6;
                        _batches[^1] = updatedLast;
                    }
                    else
                    {
                        _batches.Add(new DrawBatch
                        {
                            TextureHandle = texHandle,
                            IndexOffset = _indices.Count,
                            IndexCount = 6,
                            IsSDF = isSDF
                        });
                    }
                }
                else
                {
                    _batches.Add(new DrawBatch
                    {
                        TextureHandle = texHandle,
                        IndexOffset = _indices.Count,
                        IndexCount = 6,
                        IsSDF = isSDF
                    });
                }

                // Emit 4 vertices + 6 indices for a quad.
                // UvTurns rotates the texture clockwise inside the same rectangle.
                uint baseIdx = (uint)_vertices.Count;
                int turns = quad.UvTurns % 4;
                if (turns < 0) turns += 4;
                float u0 = quad.U0, v0 = quad.V0, u1 = quad.U1, v1 = quad.V1;
                float cu0 = u0, cv0 = v0, cu1 = u1, cv1 = v0, cu2 = u1, cv2 = v1, cu3 = u0, cv3 = v1;
                float PickU(int corner)
                {
                    int s = (corner + turns) % 4;
                    return s == 0 ? cu0 : s == 1 ? cu1 : s == 2 ? cu2 : cu3;
                }
                float PickV(int corner)
                {
                    int s = (corner + turns) % 4;
                    return s == 0 ? cv0 : s == 1 ? cv1 : s == 2 ? cv2 : cv3;
                }

                // SkewX shears the quad horizontally around SkewOriginY (italic text).
                float sk0 = (quad.Y0 - quad.SkewOriginY) * quad.SkewX;
                float sk1 = (quad.Y1 - quad.SkewOriginY) * quad.SkewX;
                _vertices.Add(new UIVertex { PosX = quad.X0 + sk0, PosY = quad.Y0, UvX = PickU(0), UvY = PickV(0), R = quad.R, G = quad.G, B = quad.B, A = quad.A });
                _vertices.Add(new UIVertex { PosX = quad.X1 + sk0, PosY = quad.Y0, UvX = PickU(1), UvY = PickV(1), R = quad.R, G = quad.G, B = quad.B, A = quad.A });
                _vertices.Add(new UIVertex { PosX = quad.X1 + sk1, PosY = quad.Y1, UvX = PickU(2), UvY = PickV(2), R = quad.R, G = quad.G, B = quad.B, A = quad.A });
                _vertices.Add(new UIVertex { PosX = quad.X0 + sk1, PosY = quad.Y1, UvX = PickU(3), UvY = PickV(3), R = quad.R, G = quad.G, B = quad.B, A = quad.A });

                _indices.Add(baseIdx + 0);
                _indices.Add(baseIdx + 1);
                _indices.Add(baseIdx + 2);
                _indices.Add(baseIdx + 0);
                _indices.Add(baseIdx + 2);
                _indices.Add(baseIdx + 3);
            }
        }

        private void FlushBatches(in SN.Matrix4x4 mvp)
        {
            if (_vertices.Count == 0 || _batches.Count == 0) return;

            long gen = _shaders.ReloadGeneration;
            if (gen != _seenReloadGen)
            {
                _seenReloadGen = gen;
                _uiShader = _shaders.GetBuiltin(ShaderSources.Paths.UIVert, ShaderSources.Paths.UIFrag, throwOnInitialError: false);
                _textShader = _shaders.GetBuiltin(ShaderSources.Paths.UIVert, ShaderSources.Paths.UITextFrag, throwOnInitialError: false);
            }

            // Upload vertex data. Grass instancing can leave a divisor on attrib 2,
            // which is this buffer's color. Force per-vertex fetch before drawing text.
            _gl.BindVertexArray(_vao);
            _gl.VertexAttribDivisor(0, 0);
            _gl.VertexAttribDivisor(1, 0);
            _gl.VertexAttribDivisor(2, 0);
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
            int vertBytes = _vertices.Count * Marshal.SizeOf<UIVertex>();
            unsafe
            {
                fixed (UIVertex* ptr = CollectionsMarshal.AsSpan(_vertices))
                {
                    if (vertBytes > _vboCapacityBytes)
                    {
                        _vboCapacityBytes = Math.Max(vertBytes, _vboCapacityBytes * 2);
                        _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)_vboCapacityBytes, null, BufferUsageARB.StreamDraw);
                    }
                    _gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)vertBytes, ptr);
                }
            }

            // Upload index data
            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ebo);
            int idxBytes = _indices.Count * sizeof(uint);
            unsafe
            {
                fixed (uint* ptr = CollectionsMarshal.AsSpan(_indices))
                {
                    if (idxBytes > _eboCapacityBytes)
                    {
                        _eboCapacityBytes = Math.Max(idxBytes, _eboCapacityBytes * 2);
                        _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)_eboCapacityBytes, null, BufferUsageARB.StreamDraw);
                    }
                    _gl.BufferSubData(BufferTargetARB.ElementArrayBuffer, 0, (nuint)idxBytes, ptr);
                }
            }

            // Draw batches
            ShaderProgram? activeShader = null;

            foreach (var batch in _batches)
            {
                var shader = batch.IsSDF ? _textShader : _uiShader;
                if (shader == null) continue;

                if (shader != activeShader)
                {
                    shader.Use();
                    shader.SetMatrix4("uMVP", in mvp);

                    if (!batch.IsSDF)
                        shader.SetInt("uHasTexture", batch.TextureHandle != _whiteTexture ? 1 : 0);

                    shader.SetTexture("uTex", 0);
                    activeShader = shader;
                }
                else if (!batch.IsSDF)
                {
                    shader.SetInt("uHasTexture", batch.TextureHandle != _whiteTexture ? 1 : 0);
                }

                _gl.ActiveTexture(TextureUnit.Texture0);
                _gl.BindTexture(TextureTarget.Texture2D, batch.TextureHandle);

                unsafe
                {
                    _gl.DrawElements(PrimitiveType.Triangles,
                        (uint)batch.IndexCount,
                        DrawElementsType.UnsignedInt,
                        (void*)(batch.IndexOffset * sizeof(uint)));
                }
            }

            GlVertexArray.Unbind(_gl);
        }

        static bool ClipQuad(ref UIQuad quad, in RectTransform.Rect clip)
        {
            float qx0 = Math.Min(quad.X0, quad.X1);
            float qx1 = Math.Max(quad.X0, quad.X1);
            float qy0 = Math.Min(quad.Y0, quad.Y1);
            float qy1 = Math.Max(quad.Y0, quad.Y1);
            float cx0 = clip.X, cy0 = clip.Y, cx1 = clip.X + clip.Width, cy1 = clip.Y + clip.Height;
            if (qx1 <= cx0 || qx0 >= cx1 || qy1 <= cy0 || qy0 >= cy1)
                return false;

            float nx0 = Math.Max(qx0, cx0);
            float ny0 = Math.Max(qy0, cy0);
            float nx1 = Math.Min(qx1, cx1);
            float ny1 = Math.Min(qy1, cy1);
            float w = qx1 - qx0, h = qy1 - qy0;
            if (w > 1e-5f)
            {
                float uL = quad.X0 <= quad.X1 ? quad.U0 : quad.U1;
                float uR = quad.X0 <= quad.X1 ? quad.U1 : quad.U0;
                float nu0 = uL + (uR - uL) * ((nx0 - qx0) / w);
                float nu1 = uL + (uR - uL) * ((nx1 - qx0) / w);
                if (quad.X0 <= quad.X1) { quad.U0 = nu0; quad.U1 = nu1; }
                else { quad.U1 = nu0; quad.U0 = nu1; }
            }
            if (h > 1e-5f)
            {
                float vB = quad.Y0 <= quad.Y1 ? quad.V0 : quad.V1;
                float vT = quad.Y0 <= quad.Y1 ? quad.V1 : quad.V0;
                float nv0 = vB + (vT - vB) * ((ny0 - qy0) / h);
                float nv1 = vB + (vT - vB) * ((ny1 - qy0) / h);
                if (quad.Y0 <= quad.Y1) { quad.V0 = nv0; quad.V1 = nv1; }
                else { quad.V1 = nv0; quad.V0 = nv1; }
            }
            if (quad.X0 <= quad.X1) { quad.X0 = nx0; quad.X1 = nx1; }
            else { quad.X0 = nx1; quad.X1 = nx0; }
            if (quad.Y0 <= quad.Y1) { quad.Y0 = ny0; quad.Y1 = ny1; }
            else { quad.Y0 = ny1; quad.Y1 = ny0; }
            return true;
        }

        public void Dispose()
        {
            // _uiShader and _textShader are owned and disposed by ShaderLibrary.
            _uiShader = null;
            _textShader = null;

            if (_vao != 0) { _gl.DeleteVertexArray(_vao); _vao = 0; }
            if (_vbo != 0) { _gl.DeleteBuffer(_vbo); _vbo = 0; }
            if (_ebo != 0) { _gl.DeleteBuffer(_ebo); _ebo = 0; }
            if (_whiteTexture != 0) { _gl.DeleteTexture(_whiteTexture); _whiteTexture = 0; }
            foreach (var entry in _dynamicAtlases.Values) entry.Gpu.Dispose();
            _dynamicAtlases.Clear();
            _lastTexture = null;
        }
    }
}
