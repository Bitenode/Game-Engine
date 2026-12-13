using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Instant play-mode planet edits by moving existing shell mesh vertices — no chunk rebuild.
/// </summary>
public static class PlanetShellDeformer
{
    public static bool TryDeformMesh(
        Game_Engine.Core.Mesh mesh,
        PlanetDensitySampler sampler,
        SN.Vector3 localEditCenter,
        float localInfluenceRadius,
        float vertexSpacing,
        int gridN = 0,
        byte transitionMask = 0,
        int transitionStride = 0)
    {
        if (!mesh.IsPlanetMesh && (mesh.Vertices == null || mesh.Vertices.Length == 0))
            return false;

        var verts = mesh.Vertices;
        if (verts == null || verts.Length == 0)
            return false;

        int n = gridN;
        int gridCount = n >= 2 ? n * n : 0;
        bool knownLayout = gridCount > 0 && verts.Length >= gridCount;
        bool hasSkirts = knownLayout && verts.Length == gridCount + 4 * n;
        int size = n - 1;

        // Skirt verts hang a fixed length under their edge vert. Remember that
        // length so they follow the edge instead of being pulled up to the surface.
        float[]? skirtDrop = null;
        if (hasSkirts)
        {
            skirtDrop = new float[4 * n];
            for (int i = 0; i < n; i++)
            {
                for (int k = 0; k < 4; k++)
                {
                    int src = SkirtSource(i, k, n, size);
                    skirtDrop[4 * i + k] = verts[src].Length() - verts[gridCount + 4 * i + k].Length();
                }
            }
        }

        // Only verts the brush can have moved. A 3× reach dragged T-junction snapped
        // edge verts back onto the exact surface and opened cracks to the coarse
        // neighbour (dark triangles beside every dig).
        float reach = localInfluenceRadius + MathF.Max(vertexSpacing, 1f);
        float reachSq = reach * reach;
        bool changed = false;
        int limit = knownLayout ? gridCount : verts.Length;

        for (int i = 0; i < limit; i++)
        {
            var p = verts[i];
            if (SN.Vector3.DistanceSquared(p, localEditCenter) > reachSq)
                continue;

            float lenSq = p.LengthSquared();
            if (lenSq < 1e-10f)
                continue;

            var dir = p / MathF.Sqrt(lenSq);
            float newR = sampler != null
                ? sampler.SampleMeshSurfaceRadius(dir)
                : p.Length();
            var np = dir * newR;
            if (SN.Vector3.DistanceSquared(p, np) <= 1e-8f)
                continue;

            verts[i] = np;
            changed = true;
        }

        if (!changed)
            return false;

        if (knownLayout && transitionMask != 0 && size >= 2)
            ResnapTJunctions(verts, n, size, transitionMask, transitionStride);

        if (hasSkirts && skirtDrop != null)
        {
            for (int i = 0; i < n; i++)
            {
                for (int k = 0; k < 4; k++)
                {
                    int src = SkirtSource(i, k, n, size);
                    var e = verts[src];
                    float r = e.Length();
                    if (r < 1e-6f) continue;
                    float drop = skirtDrop[4 * i + k];
                    verts[gridCount + 4 * i + k] = (e / r) * MathF.Max(r * 0.5f, r - drop);
                }
            }
        }

        if (knownLayout && mesh.Normals != null && mesh.Normals.Length == verts.Length)
        {
            // Grid normals like the generator. Smooth normals over the index list
            // fold the inward skirt faces into every edge vertex and tilt the
            // lighting along chunk borders (dark bands after each dig).
            RebuildGridNormals(verts, mesh.Normals, n, size, hasSkirts);
            mesh.NotifyVerticesChanged(recalculateNormals: false);
        }
        else
        {
            mesh.NotifyVerticesChanged();
        }
        return true;
    }

    static void RebuildGridNormals(SN.Vector3[] verts, SN.Vector3[] normals, int n, int size, bool hasSkirts)
    {
        for (int iy = 0; iy < n; iy++)
        {
            int iyD = Math.Max(0, iy - 1);
            int iyU = Math.Min(size, iy + 1);
            for (int ix = 0; ix < n; ix++)
            {
                int ixL = Math.Max(0, ix - 1);
                int ixR = Math.Min(size, ix + 1);
                int i = iy * n + ix;
                var dU = verts[iy * n + ixR] - verts[iy * n + ixL];
                var dV = verts[iyU * n + ix] - verts[iyD * n + ix];
                var nn = SN.Vector3.Cross(dU, dV);
                float len = nn.Length();
                if (len < 1e-8f)
                    continue;
                nn /= len;
                var radial = verts[i];
                if (radial.LengthSquared() > 1e-8f && SN.Vector3.Dot(nn, radial) < 0f)
                    nn = -nn;
                normals[i] = nn;
            }
        }

        if (!hasSkirts)
            return;
        int gridCount = n * n;
        for (int i = 0; i < n; i++)
            for (int k = 0; k < 4; k++)
                normals[gridCount + 4 * i + k] = normals[SkirtSource(i, k, n, size)];
    }

    /// <summary>Edge vertex a skirt vertex hangs from. Order matches AddInwardSkirts: left, right, bottom, top per row.</summary>
    static int SkirtSource(int i, int k, int n, int size) => k switch
    {
        0 => i * n,
        1 => i * n + size,
        2 => i,
        _ => size * n + i,
    };

    /// <summary>Same rule as the mesh generator: odd edge verts sit on the coarse neighbour's edge.</summary>
    static void ResnapTJunctions(SN.Vector3[] verts, int n, int size, byte mask, int stridePacked)
    {
        void SnapCol(int ix, int stride)
        {
            if (stride < 2) stride = 2;
            for (int iy = 1; iy < size; iy++)
            {
                if (iy % stride == 0) continue;
                int y0 = (iy / stride) * stride;
                int y1 = Math.Min(size, y0 + stride);
                float t = (iy - y0) / (float)(y1 - y0);
                verts[iy * n + ix] = SN.Vector3.Lerp(verts[y0 * n + ix], verts[y1 * n + ix], t);
            }
        }

        void SnapRow(int iy, int stride)
        {
            if (stride < 2) stride = 2;
            for (int ix = 1; ix < size; ix++)
            {
                if (ix % stride == 0) continue;
                int x0 = (ix / stride) * stride;
                int x1 = Math.Min(size, x0 + stride);
                float t = (ix - x0) / (float)(x1 - x0);
                verts[iy * n + ix] = SN.Vector3.Lerp(verts[iy * n + x0], verts[iy * n + x1], t);
            }
        }

        if ((mask & 1) != 0) SnapCol(0, (stridePacked >> 0) & 0xFF);
        if ((mask & 2) != 0) SnapCol(size, (stridePacked >> 8) & 0xFF);
        if ((mask & 4) != 0) SnapRow(0, (stridePacked >> 16) & 0xFF);
        if ((mask & 8) != 0) SnapRow(size, (stridePacked >> 24) & 0xFF);
    }

    /// <summary>
    /// Open a dig mouth into an occupancy tunnel without lowering height columns
    /// (which trenches back to the sky). Drops shell triangles whose centroid
    /// sits inside the dig sphere.
    /// </summary>
    public static bool TryPunchDigMouth(
        Game_Engine.Core.Mesh mesh,
        SN.Vector3 localDigCenter,
        float localDigRadius,
        float vertexSpacing = 0f)
    {
        var verts = mesh.Vertices;
        var tris = mesh.TriIndices;
        if (verts == null || tris == null || tris.Length < 3 || localDigRadius < 0.2f)
            return false;

        // Big enough to see and step into. Downward digs never call this. On a
        // coarser shell the mouth must reach at least one triangle centroid.
        float r = MathF.Max(Math.Clamp(localDigRadius, 0.8f, 4f), vertexSpacing * 0.75f);
        float rSq = r * r;
        var kept = new List<int>(tris.Length);
        bool punched = false;
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            if ((uint)a >= (uint)verts.Length || (uint)b >= (uint)verts.Length || (uint)c >= (uint)verts.Length)
            {
                kept.Add(a); kept.Add(b); kept.Add(c);
                continue;
            }
            var mid = (verts[a] + verts[b] + verts[c]) * (1f / 3f);
            if (SN.Vector3.DistanceSquared(mid, localDigCenter) <= rSq)
            {
                punched = true;
                continue;
            }
            kept.Add(a); kept.Add(b); kept.Add(c);
        }

        if (!punched || kept.Count == tris.Length)
            return false;

        mesh.SetTriIndices(kept.ToArray());
        return true;
    }

    public static float EstimateVertexSpacing(QuadNode node, float planetRadius, int chunkSize)
    {
        int size = Math.Max(1, chunkSize);
        var a = CubeSphereMath.FaceUVToDirection(node.Face, node.U0, node.V0) * planetRadius;
        var b = CubeSphereMath.FaceUVToDirection(node.Face, node.U1, node.V0) * planetRadius;
        var c = CubeSphereMath.FaceUVToDirection(node.Face, node.U0, node.V1) * planetRadius;
        float sizeU = SN.Vector3.Distance(a, b);
        float sizeV = SN.Vector3.Distance(a, c);
        return MathF.Max(sizeU, sizeV) / size;
    }
}
