#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Game_Engine.Core.Importers;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// CPU soft-lit mesh rasterizer used by the Inspector when a model asset is selected.
/// </summary>
public static class ModelPreviewRenderer
{
    public const int DefaultSize = 256;
    const int MaxTriangles = 80_000;

    /// <summary>Load meshes for <paramref name="absOrRelPath"/> and render a lit preview bitmap.</summary>
    public static WriteableBitmap? RenderFromFile(string absOrRelPath, int size = DefaultSize)
    {
        if (string.IsNullOrWhiteSpace(absOrRelPath)) return null;

        string abs = absOrRelPath;
        try
        {
            if (!Path.IsPathRooted(abs))
            {
                var root = ProjectService.Current?.RootPath;
                if (!string.IsNullOrWhiteSpace(root))
                    abs = Path.GetFullPath(Path.Combine(root, absOrRelPath));
            }
            abs = Path.GetFullPath(abs);
        }
        catch { return null; }

        if (!File.Exists(abs)) return null;

        try
        {
            var meshes = ModelImporter.LoadModelMeshParts(abs);
            if (meshes == null || meshes.Count == 0) return null;
            return Render(meshes, size);
        }
        catch (Exception ex)
        {
            Log.Warning($"[ModelPreview] Failed to render '{Path.GetFileName(abs)}': {ex.Message}");
            return null;
        }
    }

    public static WriteableBitmap? Render(IReadOnlyList<Mesh> meshes, int size = DefaultSize)
    {
        if (meshes == null || meshes.Count == 0 || size < 8) return null;

        // Bounds
        var min = new SN.Vector3(float.MaxValue);
        var max = new SN.Vector3(float.MinValue);
        int totalTris = 0;
        for (int m = 0; m < meshes.Count; m++)
        {
            var mesh = meshes[m];
            if (mesh?.Vertices == null || mesh.Vertices.Length == 0) continue;
            mesh.GetLocalBounds(out var bmin, out var bmax);
            min = SN.Vector3.Min(min, bmin);
            max = SN.Vector3.Max(max, bmax);
            totalTris += (mesh.TriIndices?.Length ?? 0) / 3;
        }

        if (min.X > max.X) return null;

        var center = (min + max) * 0.5f;
        float radius = MathF.Max(0.001f, SN.Vector3.Distance(min, max) * 0.5f);

        // Orbit camera looking at center
        float yaw = 0.65f, pitch = 0.35f;
        var eyeOffset = new SN.Vector3(
            MathF.Cos(pitch) * MathF.Sin(yaw),
            MathF.Sin(pitch),
            MathF.Cos(pitch) * MathF.Cos(yaw));
        var eye = center + eyeOffset * (radius * 2.6f);
        var up = SN.Vector3.UnitY;
        var view = SN.Matrix4x4.CreateLookAt(eye, center, up);
        float aspect = 1f;
        var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(35f * MathF.PI / 180f, aspect, 0.01f, radius * 40f);
        var vp = view * proj;

        var lightDir = SN.Vector3.Normalize(new SN.Vector3(0.45f, 0.85f, 0.35f));
        var lightCol = new SN.Vector3(1.05f, 1.0f, 0.95f);
        var ambient = new SN.Vector3(0.18f, 0.20f, 0.24f);
        var albedo = new SN.Vector3(0.72f, 0.76f, 0.82f);

        var bitmap = new WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        var zbuf = new float[size * size];
        Array.Fill(zbuf, float.MaxValue);

        using (var buf = bitmap.Lock())
        {
            unsafe
            {
                var ptr = (byte*)buf.Address;
                int stride = buf.RowBytes;
                // Clear to dark gradient
                for (int y = 0; y < size; y++)
                {
                    float t = y / (float)(size - 1);
                    byte r = (byte)(28 + t * 10);
                    byte g = (byte)(30 + t * 12);
                    byte b = (byte)(36 + t * 14);
                    var row = ptr + y * stride;
                    for (int x = 0; x < size; x++)
                    {
                        row[x * 4 + 0] = b;
                        row[x * 4 + 1] = g;
                        row[x * 4 + 2] = r;
                        row[x * 4 + 3] = 255;
                    }
                }

                int drawn = 0;
                int step = totalTris > MaxTriangles ? Math.Max(1, totalTris / MaxTriangles) : 1;

                for (int mi = 0; mi < meshes.Count; mi++)
                {
                    var mesh = meshes[mi];
                    if (mesh?.Vertices == null || mesh.TriIndices == null) continue;
                    var verts = mesh.Vertices;
                    var norms = mesh.Normals;
                    var tris = mesh.TriIndices;
                    int triCount = tris.Length / 3;

                    for (int t = 0; t < triCount; t += step)
                    {
                        if (drawn >= MaxTriangles) break;
                        int i0 = tris[t * 3], i1 = tris[t * 3 + 1], i2 = tris[t * 3 + 2];
                        if ((uint)i0 >= (uint)verts.Length || (uint)i1 >= (uint)verts.Length || (uint)i2 >= (uint)verts.Length)
                            continue;

                        if (!Project(verts[i0], vp, size, out var p0, out float z0)) continue;
                        if (!Project(verts[i1], vp, size, out var p1, out float z1)) continue;
                        if (!Project(verts[i2], vp, size, out var p2, out float z2)) continue;

                        SN.Vector3 n;
                        if (norms != null && norms.Length == verts.Length)
                        {
                            n = norms[i0] + norms[i1] + norms[i2];
                            if (n.LengthSquared() < 1e-8f)
                                n = SN.Vector3.Cross(verts[i1] - verts[i0], verts[i2] - verts[i0]);
                        }
                        else
                        {
                            n = SN.Vector3.Cross(verts[i1] - verts[i0], verts[i2] - verts[i0]);
                        }
                        if (n.LengthSquared() < 1e-12f) continue;
                        n = SN.Vector3.Normalize(n);

                        // Back-face in view space (approximate using eye)
                        var faceCenter = (verts[i0] + verts[i1] + verts[i2]) / 3f;
                        if (SN.Vector3.Dot(n, eye - faceCenter) <= 0f) continue;

                        float ndl = MathF.Max(0f, SN.Vector3.Dot(n, lightDir));
                        var col = ambient + albedo * lightCol * ndl;
                        byte cr = (byte)Math.Clamp((int)(col.X * 255f), 0, 255);
                        byte cg = (byte)Math.Clamp((int)(col.Y * 255f), 0, 255);
                        byte cb = (byte)Math.Clamp((int)(col.Z * 255f), 0, 255);

                        RasterTri(ptr, stride, zbuf, size,
                            p0, z0, p1, z1, p2, z2, cr, cg, cb);
                        drawn++;
                    }
                }
            }
        }

        return bitmap;
    }

    static bool Project(SN.Vector3 v, in SN.Matrix4x4 vp, int size, out SN.Vector2 screen, out float z)
    {
        var clip = SN.Vector4.Transform(new SN.Vector4(v, 1f), vp);
        if (clip.W <= 1e-5f) { screen = default; z = 0; return false; }
        float invW = 1f / clip.W;
        float ndcX = clip.X * invW;
        float ndcY = clip.Y * invW;
        z = clip.Z * invW;
        if (z < -1f || z > 1f) { screen = default; return false; }
        screen = new SN.Vector2(
            (ndcX * 0.5f + 0.5f) * (size - 1),
            (1f - (ndcY * 0.5f + 0.5f)) * (size - 1));
        return true;
    }

    static unsafe void RasterTri(
        byte* ptr, int stride, float[] zbuf, int size,
        SN.Vector2 a, float za, SN.Vector2 b, float zb, SN.Vector2 c, float zc,
        byte cr, byte cg, byte cb)
    {
        int minX = (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X)));
        int maxX = (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X)));
        int minY = (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)));
        int maxY = (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y)));
        minX = Math.Clamp(minX, 0, size - 1);
        maxX = Math.Clamp(maxX, 0, size - 1);
        minY = Math.Clamp(minY, 0, size - 1);
        maxY = Math.Clamp(maxY, 0, size - 1);

        float area = Edge(a, b, c);
        if (MathF.Abs(area) < 1e-5f) return;
        float invArea = 1f / area;

        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                var p = new SN.Vector2(x + 0.5f, y + 0.5f);
                float w0 = Edge(b, c, p) * invArea;
                float w1 = Edge(c, a, p) * invArea;
                float w2 = Edge(a, b, p) * invArea;
                if (w0 < 0f || w1 < 0f || w2 < 0f) continue;

                float z = w0 * za + w1 * zb + w2 * zc;
                int zi = y * size + x;
                if (z >= zbuf[zi]) continue;
                zbuf[zi] = z;

                var px = ptr + y * stride + x * 4;
                px[0] = cb;
                px[1] = cg;
                px[2] = cr;
                px[3] = 255;
            }
        }
    }

    static float Edge(SN.Vector2 a, SN.Vector2 b, SN.Vector2 c)
        => (c.X - a.X) * (b.Y - a.Y) - (c.Y - a.Y) * (b.X - a.X);
}
