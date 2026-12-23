using System;
using SN = System.Numerics;

namespace Game_Engine.Core;

/// <summary>
/// Per-vertex tangent generation in the MikkTSpace convention: <c>xyz</c> is the unit tangent along +U,
/// orthogonal to the vertex normal, and <c>w</c> (±1) is the bitangent sign so that
/// <c>bitangent = w * cross(normal, tangent)</c> points along +V.
/// </summary>
/// <remarks>
/// Each triangle corner contributes its normalized UV tangent projected onto the vertex normal plane,
/// weighted by the corner angle (as MikkTSpace does). Contributions are grouped by handedness; a vertex
/// shared by mirrored and unmirrored triangles keeps the dominant group instead of averaging to zero
/// (MikkTSpace would split such a vertex, which an index buffer cannot do here).
/// </remarks>
public static class MeshTangents
{
    /// <summary>Generate tangents for an indexed triangle mesh. Never returns null; vertices without a usable UV gradient get an orthonormal fallback with w = +1.</summary>
    public static SN.Vector4[] Generate(SN.Vector3[] positions, SN.Vector3[]? normals, SN.Vector2[]? uvs, int[]? tris)
    {
        int n = positions?.Length ?? 0;
        var result = new SN.Vector4[n];
        if (n == 0) return result;

        if (normals == null || normals.Length < n)
            normals = AreaWeightedNormals(positions!, tris ?? Array.Empty<int>());

        var accPos = new SN.Vector3[n];
        var accNeg = new SN.Vector3[n];
        var wPos = new float[n];
        var wNeg = new float[n];

        if (uvs != null && uvs.Length >= n && tris != null)
        {
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                int i0 = tris[i], i1 = tris[i + 1], i2 = tris[i + 2];
                if ((uint)i0 >= (uint)n || (uint)i1 >= (uint)n || (uint)i2 >= (uint)n) continue;

                var p0 = positions![i0]; var p1 = positions[i1]; var p2 = positions[i2];
                var t0 = uvs[i0]; var t1 = uvs[i1]; var t2 = uvs[i2];

                var e1 = p1 - p0;
                var e2 = p2 - p0;
                float du1 = t1.X - t0.X, dv1 = t1.Y - t0.Y;
                float du2 = t2.X - t0.X, dv2 = t2.Y - t0.Y;
                float det = du1 * dv2 - du2 * dv1;
                if (det == 0f) continue;
                float r = 1f / det;
                if (!float.IsFinite(r)) continue;

                var sdir = (e1 * dv2 - e2 * dv1) * r; // dP/dU
                var tdir = (e2 * du1 - e1 * du2) * r; // dP/dV
                if (!IsFinite(sdir) || !IsFinite(tdir)) continue;

                Corner(i0, p0, p1, p2);
                Corner(i1, p1, p2, p0);
                Corner(i2, p2, p0, p1);

                void Corner(int vi, SN.Vector3 pc, SN.Vector3 pNext, SN.Vector3 pPrev)
                {
                    var nv = SafeNormalize(normals[vi], SN.Vector3.UnitY);

                    var t = sdir - nv * SN.Vector3.Dot(nv, sdir);
                    float tl = t.Length();
                    if (!(tl > 1e-20f)) return;
                    t /= tl;

                    var a = pNext - pc; a -= nv * SN.Vector3.Dot(nv, a);
                    var b = pPrev - pc; b -= nv * SN.Vector3.Dot(nv, b);
                    float la = a.Length(), lb = b.Length();
                    if (!(la > 1e-20f) || !(lb > 1e-20f)) return;
                    float angle = MathF.Acos(Math.Clamp(SN.Vector3.Dot(a, b) / (la * lb), -1f, 1f));
                    if (!(angle > 0f)) return;

                    if (SN.Vector3.Dot(SN.Vector3.Cross(nv, t), tdir) >= 0f)
                    {
                        accPos[vi] += t * angle;
                        wPos[vi] += angle;
                    }
                    else
                    {
                        accNeg[vi] += t * angle;
                        wNeg[vi] += angle;
                    }
                }
            }
        }

        for (int v = 0; v < n; v++)
        {
            var nv = SafeNormalize(normals[v], SN.Vector3.UnitY);
            bool posFirst = wPos[v] >= wNeg[v];
            if (TryFinish(nv, posFirst ? accPos[v] : accNeg[v], posFirst ? 1f : -1f, out result[v])) continue;
            if (TryFinish(nv, posFirst ? accNeg[v] : accPos[v], posFirst ? -1f : 1f, out result[v])) continue;
            result[v] = Fallback(nv);
        }
        return result;
    }

    /// <summary>
    /// Tangent from an imported tangent/bitangent pair: <c>xyz</c> is Gram-Schmidt orthonormalized against
    /// <paramref name="normal"/>, <c>w</c> is the side of <c>cross(normal, tangent)</c> the bitangent lies on.
    /// Returns false when the inputs are degenerate or not finite.
    /// </summary>
    public static bool TryFromTangentBitangent(SN.Vector3 normal, SN.Vector3 tangent, SN.Vector3 bitangent, out SN.Vector4 result)
    {
        result = default;
        if (!IsFinite(normal) || !IsFinite(tangent) || !IsFinite(bitangent)) return false;
        float nl = normal.Length();
        if (!(nl > 1e-12f)) return false;
        var nv = normal / nl;
        float w = SN.Vector3.Dot(SN.Vector3.Cross(nv, tangent), bitangent) < 0f ? -1f : 1f;
        return TryFinish(nv, tangent, w, out result);
    }

    /// <summary>
    /// Transform tangents in place by the linear part of <paramref name="m"/> (tangents follow the
    /// surface, so this is the matrix itself, not the normal matrix). A mirroring matrix flips w.
    /// </summary>
    public static void Transform(SN.Vector4[] tangents, in SN.Matrix4x4 m)
    {
        if (tangents == null) return;
        bool mirrored = Determinant3x3(m) < 0f;
        for (int i = 0; i < tangents.Length; i++)
            tangents[i] = Transform(tangents[i], m, mirrored);
    }

    internal static SN.Vector4 Transform(SN.Vector4 tangent, in SN.Matrix4x4 m, bool mirrored)
    {
        var t = SN.Vector3.TransformNormal(new SN.Vector3(tangent.X, tangent.Y, tangent.Z), m);
        float len = t.Length();
        if (len > 1e-12f) t /= len;
        return new SN.Vector4(t, mirrored ? -tangent.W : tangent.W);
    }

    /// <summary>Determinant of the upper-left 3×3 (negative for mirroring transforms).</summary>
    public static float Determinant3x3(in SN.Matrix4x4 m)
        => m.M11 * (m.M22 * m.M33 - m.M23 * m.M32)
         - m.M12 * (m.M21 * m.M33 - m.M23 * m.M31)
         + m.M13 * (m.M21 * m.M32 - m.M22 * m.M31);

    /// <summary>
    /// Vertex tangent streams are used in Linear projects only. Gamma projects keep the legacy screen-space
    /// cotangent frame (shaders fall back to it when the stream is absent), so their normal maps look unchanged.
    /// </summary>
    public static bool VertexTangentsEnabled => Game_Engine.Core.Rendering.ProjectQualitySettings.LinearActive;

    /// <summary>True when <paramref name="mat"/> binds a normal (or bump) map — the cue renderers use to request tangents.</summary>
    public static bool MaterialHasNormalMap(Material? mat)
    {
        var textures = mat?.Textures;
        if (textures == null) return false;
        for (int i = 0; i < textures.Count; i++)
        {
            switch (textures[i])
            {
                case RuntimeTexSlot rts when rts.Texture != null:
                    var usage = rts.Usage ?? "";
                    if (usage.Contains("normal", StringComparison.OrdinalIgnoreCase)
                        || usage.Contains("bump", StringComparison.OrdinalIgnoreCase))
                        return true;
                    break;
                case MaterialTexture mt when mt.Texture != null && mt.Usage == MaterialTexture.TexUsage.Normal:
                    return true;
            }
        }
        return false;
    }

    static bool TryFinish(SN.Vector3 nv, SN.Vector3 t, float w, out SN.Vector4 result)
    {
        t -= nv * SN.Vector3.Dot(nv, t);
        float len = t.Length();
        if (len > 1e-6f && float.IsFinite(len))
        {
            result = new SN.Vector4(t / len, w);
            return true;
        }
        result = default;
        return false;
    }

    /// <summary>Unit tangent orthogonal to <paramref name="nv"/>, preferring +X, with w = +1.</summary>
    static SN.Vector4 Fallback(SN.Vector3 nv)
    {
        var axis = MathF.Abs(nv.X) < 0.9f ? SN.Vector3.UnitX : SN.Vector3.UnitZ;
        var t = SN.Vector3.Normalize(axis - nv * SN.Vector3.Dot(nv, axis));
        return new SN.Vector4(t, 1f);
    }

    static SN.Vector3[] AreaWeightedNormals(SN.Vector3[] positions, int[] tris)
    {
        var n = new SN.Vector3[positions.Length];
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            if ((uint)a >= (uint)n.Length || (uint)b >= (uint)n.Length || (uint)c >= (uint)n.Length) continue;
            var fn = SN.Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            n[a] += fn; n[b] += fn; n[c] += fn;
        }
        for (int i = 0; i < n.Length; i++) n[i] = SafeNormalize(n[i], SN.Vector3.UnitY);
        return n;
    }

    static SN.Vector3 SafeNormalize(SN.Vector3 v, SN.Vector3 fallback)
    {
        float l = v.Length();
        return l > 1e-12f && float.IsFinite(l) ? v / l : fallback;
    }

    static bool IsFinite(SN.Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
