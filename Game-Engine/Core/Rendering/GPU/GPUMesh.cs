#nullable enable
using System;
using Silk.NET.OpenGL;
using SN = System.Numerics;
using Profiler = Game_Engine.Core.Profiler;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Manages a VAO / VBO / EBO on the GPU for an engine Mesh.
/// Non-skinned layout: [Position3, Normal3, UV2] = 32 bytes interleaved.
/// Skinned layout:     [Position3, Normal3, UV2, BoneIdx4_as_float, BoneWeight4] = 64 bytes interleaved.
/// When the mesh requested tangents (<see cref="Mesh.TangentsRequested"/>) and has UV0, a Tangent4 is
/// appended to either layout (48 / 80 bytes) at <see cref="TangentLocation"/>. Planet meshes never carry one.
/// </summary>
public sealed class GPUMesh : IDisposable
{
    /// <summary>Attribute location of the tangent (xyz) + bitangent sign (w). 0–2 vertex, 3–4 bones/blend, 5–8 instancing.</summary>
    public const uint TangentLocation = 9;
    public const int StaticStrideBytes = 32;
    public const int StaticTangentStrideBytes = 48;
    public const int SkinnedStrideBytes = 64;
    public const int SkinnedTangentStrideBytes = 80;

    /// <summary>Byte offset of the tangent inside a vertex: right after the static or skinned attributes.</summary>
    public static int TangentOffsetBytes(bool skinned) => skinned ? SkinnedStrideBytes : StaticStrideBytes;

    private readonly GL _gl;

    public uint VAO { get; private set; }
    public uint VBO { get; private set; }
    public uint EBO { get; private set; }
    public int IndexCount { get; private set; }
    public int LineIndexCount { get; private set; }

    /// <summary>True if the last Upload() included bone data.</summary>
    public bool IsSkinned { get; private set; }

    /// <summary>True if the last Upload() included a tangent stream at <see cref="TangentLocation"/>.</summary>
    public bool HasTangents { get; private set; }

    /// <summary><see cref="Mesh.TangentsRequested"/> at the last Upload(); the cache re-uploads when the mesh's flag changes.</summary>
    public bool TangentsRequestedAtUpload { get; private set; }

    /// <summary>Vertex stride in bytes of the last upload.</summary>
    public int VertexStrideBytes { get; private set; } = StaticStrideBytes;

    private uint _lineEBO;
    private long _vertexBytes, _indexBytes, _lineBytes;

    /// <summary>Estimated GPU bytes held by this mesh's vertex, index and line buffers.</summary>
    public long GpuBytes => _vertexBytes + _indexBytes + _lineBytes;

    void ReportGpuBytes(long vertexBytes, long indexBytes)
    {
        _vertexBytes = vertexBytes;
        _indexBytes = indexBytes;
        GpuMemoryStats.SetMesh(this, GpuBytes);
    }

    public GPUMesh(GL gl)
    {
        _gl = gl;
        VAO = _gl.GenVertexArray();
        VBO = _gl.GenBuffer();
        EBO = _gl.GenBuffer();
        _lineEBO = _gl.GenBuffer();
    }

    /// <summary>
    /// Upload mesh data to the GPU. Call whenever the mesh changes.
    /// </summary>
    public unsafe void Upload(Mesh mesh)
    {
        var verts = mesh.Vertices;
        var normals = mesh.Normals;
        var uvs = mesh.UVs;
        var tris = mesh.TriIndices;
        var lines = mesh.LineIndices;
        TangentsRequestedAtUpload = mesh.TangentsRequested;

        if (verts == null || tris == null) return;

        int vertCount = verts.Length;
        if (vertCount <= 0 || tris.Length < 3) return;

        // A LOD transition that indexes past the vertex buffer faults inside ANGLE.
        // The exception usually surfaces on the next draw (the fullscreen post triangle).
        for (int i = 0; i < tris.Length; i++)
        {
            if ((uint)tris[i] >= (uint)vertCount)
            {
                IndexCount = 0;
                return;
            }
        }

        IndexCount = tris.Length;
        LineIndexCount = lines?.Length ?? 0;
        IsSkinned = mesh.HasBones;

        if (mesh.IsPlanetMesh)
            UploadPlanet(mesh, mesh.PlanetBlendIndices, mesh.PlanetBlendWeights);
        else
        {
            IsPlanet = false;
            var tangents = mesh.TangentsRequested ? mesh.EnsureTangents() : null;
            if (tangents != null && tangents.Length < vertCount) tangents = null;
            if (IsSkinned)
                UploadSkinned(mesh, vertCount, tangents);
            else
                UploadStatic(mesh, vertCount, tangents);
        }

        // Line EBO (for wireframe). The element-buffer binding belongs to the VAO that
        // is still current on Xbox (binding array 0 is illegal there). Putting 0 in
        // that slot makes DrawElements read client memory at address 0 and access-violate.
        if (lines != null && lines.Length > 0)
        {
            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _lineEBO);
            fixed (int* ptr = lines)
            {
                _gl.BufferData(BufferTargetARB.ElementArrayBuffer,
                    (nuint)(lines.Length * sizeof(int)), ptr, BufferUsageARB.DynamicDraw);
            }
            _lineBytes = (long)lines.Length * sizeof(int);
            GpuMemoryStats.SetMesh(this, GpuBytes);
        }
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, EBO);
    }

    /// <summary>Upload non-skinned mesh: [Pos3, Norm3, UV2] = 32 bytes/vert, plus [Tangent4] = 48 bytes/vert when given.</summary>
    private unsafe void UploadStatic(Mesh mesh, int vertCount, SN.Vector4[]? tangents)
    {
        var verts = mesh.Vertices;
        var normals = mesh.Normals;
        var uvs = mesh.UVs;
        var tris = mesh.TriIndices;

        int STRIDE = (tangents != null ? StaticTangentStrideBytes : StaticStrideBytes) / sizeof(float);
        int floatCount = vertCount * STRIDE;
        float[] data = UploadStaging.Floats(floatCount);

        for (int i = 0; i < vertCount; i++)
        {
            int off = i * STRIDE;
            data[off + 0] = verts[i].X;
            data[off + 1] = verts[i].Y;
            data[off + 2] = verts[i].Z;

            if (normals != null && i < normals.Length)
            {
                data[off + 3] = normals[i].X;
                data[off + 4] = normals[i].Y;
                data[off + 5] = normals[i].Z;
            }
            else
            {
                data[off + 3] = 0f;
                data[off + 4] = 1f;
                data[off + 5] = 0f;
            }

            if (uvs != null && i < uvs.Length)
            {
                data[off + 6] = uvs[i].X;
                data[off + 7] = uvs[i].Y;
            }
            else
            {
                data[off + 6] = 0f;
                data[off + 7] = 0f;
            }

            if (tangents != null)
            {
                data[off + 8] = tangents[i].X;
                data[off + 9] = tangents[i].Y;
                data[off + 10] = tangents[i].Z;
                data[off + 11] = tangents[i].W;
            }
        }

        _gl.BindVertexArray(VAO);

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, VBO);
        fixed (float* ptr = data)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(floatCount * sizeof(float)), ptr, BufferUsageARB.DynamicDraw);

        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, EBO);
        fixed (int* ptr = tris)
            _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(tris.Length * sizeof(int)), ptr, BufferUsageARB.DynamicDraw);
        ReportGpuBytes((long)floatCount * sizeof(float), (long)tris.Length * sizeof(int));

        HasTangents = tangents != null;
        VertexStrideBytes = STRIDE * sizeof(float);
        uint stride = (uint)VertexStrideBytes;

        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)(3 * sizeof(float)));
        _gl.EnableVertexAttribArray(2);
        _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, (void*)(6 * sizeof(float)));

        // Disable bone attribs in case this VAO was previously skinned
        _gl.DisableVertexAttribArray(3);
        _gl.DisableVertexAttribArray(4);
        BindTangentAttrib();

#if !XBOX_UWP
        _gl.BindVertexArray(0);
#endif
    }

    /// <summary>Upload skinned mesh: [Pos3, Norm3, UV2, BoneIdx4_as_float, BoneWeight4] = 64 bytes/vert, plus [Tangent4] = 80 bytes/vert when given.</summary>
    private unsafe void UploadSkinned(Mesh mesh, int vertCount, SN.Vector4[]? tangents)
    {
        var verts = mesh.Vertices;
        var normals = mesh.Normals;
        var uvs = mesh.UVs;
        var tris = mesh.TriIndices;
        var boneIndices = mesh.BoneIndices;
        var boneWeights = mesh.BoneWeights;

        int STRIDE = (tangents != null ? SkinnedTangentStrideBytes : SkinnedStrideBytes) / sizeof(float);
        int floatCount = vertCount * STRIDE;
        float[] data = UploadStaging.Floats(floatCount);

        for (int i = 0; i < vertCount; i++)
        {
            int off = i * STRIDE;

            data[off + 0] = verts[i].X;
            data[off + 1] = verts[i].Y;
            data[off + 2] = verts[i].Z;

            if (normals != null && i < normals.Length)
            { data[off + 3] = normals[i].X; data[off + 4] = normals[i].Y; data[off + 5] = normals[i].Z; }
            else
            { data[off + 3] = 0f; data[off + 4] = 1f; data[off + 5] = 0f; }

            if (uvs != null && i < uvs.Length)
            { data[off + 6] = uvs[i].X; data[off + 7] = uvs[i].Y; }
            else
            { data[off + 6] = 0f; data[off + 7] = 0f; }

            // Bone indices (as float — shader reads via vec4 then converts to int)
            int bi = i * 4;
            if (boneIndices != null && bi + 3 < boneIndices.Length)
            {
                data[off + 8] = boneIndices[bi + 0];
                data[off + 9] = boneIndices[bi + 1];
                data[off + 10] = boneIndices[bi + 2];
                data[off + 11] = boneIndices[bi + 3];
            }

            // Bone weights
            if (boneWeights != null && i < boneWeights.Length)
            {
                data[off + 12] = boneWeights[i].X;
                data[off + 13] = boneWeights[i].Y;
                data[off + 14] = boneWeights[i].Z;
                data[off + 15] = boneWeights[i].W;
            }
            else
            {
                data[off + 12] = 1f; // default: all weight on bone 0
            }

            if (tangents != null)
            {
                data[off + 16] = tangents[i].X;
                data[off + 17] = tangents[i].Y;
                data[off + 18] = tangents[i].Z;
                data[off + 19] = tangents[i].W;
            }
        }

        _gl.BindVertexArray(VAO);

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, VBO);
        fixed (float* ptr = data)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(floatCount * sizeof(float)), ptr, BufferUsageARB.DynamicDraw);

        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, EBO);
        fixed (int* ptr = tris)
            _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(tris.Length * sizeof(int)), ptr, BufferUsageARB.DynamicDraw);
        ReportGpuBytes((long)floatCount * sizeof(float), (long)tris.Length * sizeof(int));

        HasTangents = tangents != null;
        VertexStrideBytes = STRIDE * sizeof(float);
        uint stride = (uint)VertexStrideBytes; // 64 or 80 bytes

        // location 0: position (vec3)
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);

        // location 1: normal (vec3)
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)(3 * sizeof(float)));

        // location 2: uv (vec2)
        _gl.EnableVertexAttribArray(2);
        _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, (void*)(6 * sizeof(float)));

        // location 3: bone indices (vec4 — read as float, cast to int in shader)
        _gl.EnableVertexAttribArray(3);
        _gl.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, stride, (void*)(8 * sizeof(float)));

        // location 4: bone weights (vec4)
        _gl.EnableVertexAttribArray(4);
        _gl.VertexAttribPointer(4, 4, VertexAttribPointerType.Float, false, stride, (void*)(12 * sizeof(float)));

        // location 9: tangent (vec4), when present
        BindTangentAttrib();

#if !XBOX_UWP
        _gl.BindVertexArray(0);
#endif
    }

    /// <summary>True if the last upload used the planet vertex format.</summary>
    public bool IsPlanet { get; private set; }

    /// <summary>
    /// Upload planet terrain mesh: [Pos3, Norm3, UV2, BlendIdx4, BlendWt4] = 64 bytes/vert.
    /// BlendIdx are biome indices (as float), BlendWt are biome weights.
    /// </summary>
    public unsafe void UploadPlanet(Mesh mesh, SN.Vector4[]? blendIndices, SN.Vector4[]? blendWeights)
    {
        var verts = mesh.Vertices;
        var normals = mesh.Normals;
        var uvs = mesh.UVs;
        var tris = mesh.TriIndices;

        if (verts == null || tris == null) return;

        int vertCount = verts.Length;
        IndexCount = tris.Length;
        IsSkinned = false;
        IsPlanet = true;

        const int STRIDE = 16; // Pos3 + Norm3 + UV2 + BlendIdx4 + BlendWt4
        int floatCount = vertCount * STRIDE;
        float[] data = UploadStaging.Floats(floatCount);

        for (int i = 0; i < vertCount; i++)
        {
            int off = i * STRIDE;
            data[off + 0] = verts[i].X;
            data[off + 1] = verts[i].Y;
            data[off + 2] = verts[i].Z;

            if (normals != null && i < normals.Length)
            { data[off + 3] = normals[i].X; data[off + 4] = normals[i].Y; data[off + 5] = normals[i].Z; }
            else
            { data[off + 3] = 0f; data[off + 4] = 1f; data[off + 5] = 0f; }

            if (uvs != null && i < uvs.Length)
            { data[off + 6] = uvs[i].X; data[off + 7] = uvs[i].Y; }

            if (blendIndices != null && i < blendIndices.Length)
            {
                data[off + 8]  = blendIndices[i].X;
                data[off + 9]  = blendIndices[i].Y;
                data[off + 10] = blendIndices[i].Z;
                data[off + 11] = blendIndices[i].W;
            }

            if (blendWeights != null && i < blendWeights.Length)
            {
                data[off + 12] = blendWeights[i].X;
                data[off + 13] = blendWeights[i].Y;
                data[off + 14] = blendWeights[i].Z;
                data[off + 15] = blendWeights[i].W;
            }
            else
            {
                data[off + 12] = 1f;
            }
        }

        _gl.BindVertexArray(VAO);

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, VBO);
        fixed (float* ptr = data)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(floatCount * sizeof(float)), ptr, BufferUsageARB.DynamicDraw);

        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, EBO);
        fixed (int* ptr = tris)
            _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(tris.Length * sizeof(int)), ptr, BufferUsageARB.DynamicDraw);
        ReportGpuBytes((long)floatCount * sizeof(float), (long)tris.Length * sizeof(int));

        const uint stride = STRIDE * sizeof(float);

        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)(3 * sizeof(float)));
        _gl.EnableVertexAttribArray(2);
        _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, (void*)(6 * sizeof(float)));
        _gl.EnableVertexAttribArray(3);
        _gl.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, stride, (void*)(8 * sizeof(float)));
        _gl.EnableVertexAttribArray(4);
        _gl.VertexAttribPointer(4, 4, VertexAttribPointerType.Float, false, stride, (void*)(12 * sizeof(float)));
        HasTangents = false;
        VertexStrideBytes = (int)stride;
        BindTangentAttrib();

#if !XBOX_UWP
        _gl.BindVertexArray(0);
#endif
    }

    /// <summary>
    /// Point <see cref="TangentLocation"/> at this mesh's tangent stream, or disable it so the shader reads the
    /// generic value (0,0,0,1), which it treats as "no tangent". Expects VAO and VBO bound.
    /// </summary>
    private unsafe void BindTangentAttrib()
    {
        if (HasTangents)
        {
            _gl.EnableVertexAttribArray(TangentLocation);
            _gl.VertexAttribPointer(TangentLocation, 4, VertexAttribPointerType.Float, false,
                (uint)VertexStrideBytes, (void*)TangentOffsetBytes(IsSkinned));
        }
        else
        {
            _gl.DisableVertexAttribArray(TangentLocation);
            _gl.VertexAttrib4(TangentLocation, 0f, 0f, 0f, 1f);
        }
    }

    /// <summary>Draw triangles.</summary>
    public unsafe void Draw()
    {
        if (IndexCount <= 0 || VAO == 0 || EBO == 0 || VBO == 0) return;
        _gl.BindVertexArray(VAO);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, VBO);
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, EBO);
        // Grass leaves locations 2 and 3 instanced. Instanced trees/rocks/props use locations 5–8.
        // That state is not always stored on one VAO alone (especially on ANGLE/Xbox), so
        // reset divisors here before non-instanced draws.
        _gl.VertexAttribDivisor(2, 0);
        _gl.VertexAttribDivisor(3, 0);
        _gl.VertexAttribDivisor(5, 0);
        _gl.VertexAttribDivisor(6, 0);
        _gl.VertexAttribDivisor(7, 0);
        _gl.VertexAttribDivisor(8, 0);
        _gl.DisableVertexAttribArray(5);
        _gl.DisableVertexAttribArray(6);
        _gl.DisableVertexAttribArray(7);
        _gl.DisableVertexAttribArray(8);
        if (IsPlanet || IsSkinned)
        {
            uint stride = (uint)VertexStrideBytes;
            _gl.EnableVertexAttribArray(0);
            _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);
            _gl.EnableVertexAttribArray(1);
            _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)(3 * sizeof(float)));
            _gl.EnableVertexAttribArray(2);
            _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, (void*)(6 * sizeof(float)));
            _gl.EnableVertexAttribArray(3);
            _gl.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, stride, (void*)(8 * sizeof(float)));
            _gl.EnableVertexAttribArray(4);
            _gl.VertexAttribPointer(4, 4, VertexAttribPointerType.Float, false, stride, (void*)(12 * sizeof(float)));
        }
        else
        {
            uint stride = (uint)VertexStrideBytes;
            _gl.EnableVertexAttribArray(0);
            _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);
            _gl.EnableVertexAttribArray(1);
            _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)(3 * sizeof(float)));
            _gl.EnableVertexAttribArray(2);
            _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, (void*)(6 * sizeof(float)));
            _gl.DisableVertexAttribArray(3);
            _gl.DisableVertexAttribArray(4);
        }
        BindTangentAttrib();
        _gl.DrawElements(PrimitiveType.Triangles, (uint)IndexCount, DrawElementsType.UnsignedInt, (void*)0);
        Profiler.CountDrawCall();
        Profiler.CountTriangles(IndexCount / 3);
        Game_Engine.Core.Rendering.FrameProfile.CountDraw();
    }

    /// <summary>
    /// Draw triangles using per-instance data in <paramref name="instanceVbo"/>.
    /// Instance layout (stride &gt;= 48 bytes):
    ///   location 5: vec4 aInstPosScale
    ///   location 6: vec4 aInstUpYaw
    ///   location 7: vec4 aInstTint
    /// Always resets divisors and disables locations 5–7 in a <c>finally</c> block so ANGLE/Xbox
    /// never leak instanced state onto subsequent non-instanced draws.
    /// </summary>
    public unsafe void DrawInstanced(uint instanceVbo, int instanceCount, int strideBytes = 48, int byteOffset = 0)
    {
        if (IndexCount <= 0 || instanceCount <= 0 || VAO == 0 || EBO == 0 || VBO == 0 || instanceVbo == 0)
            return;

        _gl.BindVertexArray(VAO);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, VBO);
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, EBO);

        _gl.VertexAttribDivisor(2, 0);
        _gl.VertexAttribDivisor(3, 0);

        uint vertStride = (uint)VertexStrideBytes;
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, vertStride, (void*)0);
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, vertStride, (void*)(3 * sizeof(float)));
        _gl.EnableVertexAttribArray(2);
        _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, vertStride, (void*)(6 * sizeof(float)));
        _gl.DisableVertexAttribArray(3);
        _gl.DisableVertexAttribArray(4);
        BindTangentAttrib();

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, instanceVbo);
        _gl.EnableVertexAttribArray(5);
        _gl.EnableVertexAttribArray(6);
        _gl.EnableVertexAttribArray(7);
        _gl.VertexAttribDivisor(5, 1);
        _gl.VertexAttribDivisor(6, 1);
        _gl.VertexAttribDivisor(7, 1);

        uint uStride = (uint)Math.Max(48, strideBytes);
        try
        {
#if XBOX_UWP
            const int group = 64;
            for (int start = 0; start < instanceCount; start += group)
            {
                int count = Math.Min(group, instanceCount - start);
                int off = byteOffset + start * (int)uStride;
                _gl.VertexAttribPointer(5, 4, VertexAttribPointerType.Float, false, uStride, (void*)off);
                _gl.VertexAttribPointer(6, 4, VertexAttribPointerType.Float, false, uStride, (void*)(off + 16));
                _gl.VertexAttribPointer(7, 4, VertexAttribPointerType.Float, false, uStride, (void*)(off + 32));
                _gl.DrawElementsInstanced(
                    PrimitiveType.Triangles,
                    (uint)IndexCount,
                    DrawElementsType.UnsignedInt,
                    (void*)0,
                    (uint)count);
            }
#else
            _gl.VertexAttribPointer(5, 4, VertexAttribPointerType.Float, false, uStride, (void*)byteOffset);
            _gl.VertexAttribPointer(6, 4, VertexAttribPointerType.Float, false, uStride, (void*)(byteOffset + 16));
            _gl.VertexAttribPointer(7, 4, VertexAttribPointerType.Float, false, uStride, (void*)(byteOffset + 32));
            _gl.DrawElementsInstanced(
                PrimitiveType.Triangles,
                (uint)IndexCount,
                DrawElementsType.UnsignedInt,
                (void*)0,
                (uint)instanceCount);
#endif
            Profiler.CountDrawCall();
            Profiler.CountTriangles((IndexCount / 3) * instanceCount);
            Game_Engine.Core.Rendering.FrameProfile.CountDraw();
        }
        finally
        {
            _gl.VertexAttribDivisor(5, 0);
            _gl.VertexAttribDivisor(6, 0);
            _gl.VertexAttribDivisor(7, 0);
            _gl.DisableVertexAttribArray(5);
            _gl.DisableVertexAttribArray(6);
            _gl.DisableVertexAttribArray(7);
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        }
    }

    /// <summary>
    /// Draw triangles using per-instance 4x4 world matrices in <paramref name="instanceVbo"/>
    /// (for <c>Standard.vert.glsl</c> with <c>uInstanced == 2</c>).
    /// Instance layout (stride &gt;= 64 bytes, 16 floats per System.Numerics.Matrix4x4):
    ///   location 5: vec4 col0 (M11..M14)
    ///   location 6: vec4 col1 (M21..M24)
    ///   location 7: vec4 col2 (M31..M34)
    ///   location 8: vec4 col3 (M41..M44)
    /// Always resets divisors and disables locations 5–8 in a <c>finally</c> block so ANGLE/Xbox
    /// never leak instanced state onto subsequent non-instanced draws.
    /// </summary>
    public unsafe void DrawInstancedMatrices(uint instanceVbo, int instanceCount, int strideBytes = 64, int byteOffset = 0)
    {
        if (IndexCount <= 0 || instanceCount <= 0 || VAO == 0 || EBO == 0 || VBO == 0 || instanceVbo == 0)
            return;

        _gl.BindVertexArray(VAO);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, VBO);
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, EBO);

        _gl.VertexAttribDivisor(2, 0);
        _gl.VertexAttribDivisor(3, 0);

        uint vertStride = (uint)VertexStrideBytes;
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, vertStride, (void*)0);
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, vertStride, (void*)(3 * sizeof(float)));
        _gl.EnableVertexAttribArray(2);
        _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, vertStride, (void*)(6 * sizeof(float)));
        _gl.DisableVertexAttribArray(3);
        _gl.DisableVertexAttribArray(4);
        BindTangentAttrib();

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, instanceVbo);
        _gl.EnableVertexAttribArray(5);
        _gl.EnableVertexAttribArray(6);
        _gl.EnableVertexAttribArray(7);
        _gl.EnableVertexAttribArray(8);
        _gl.VertexAttribDivisor(5, 1);
        _gl.VertexAttribDivisor(6, 1);
        _gl.VertexAttribDivisor(7, 1);
        _gl.VertexAttribDivisor(8, 1);

        uint uStride = (uint)Math.Max(64, strideBytes);
        try
        {
#if XBOX_UWP
            const int group = 64;
            for (int start = 0; start < instanceCount; start += group)
            {
                int count = Math.Min(group, instanceCount - start);
                int off = byteOffset + start * (int)uStride;
                _gl.VertexAttribPointer(5, 4, VertexAttribPointerType.Float, false, uStride, (void*)off);
                _gl.VertexAttribPointer(6, 4, VertexAttribPointerType.Float, false, uStride, (void*)(off + 16));
                _gl.VertexAttribPointer(7, 4, VertexAttribPointerType.Float, false, uStride, (void*)(off + 32));
                _gl.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, uStride, (void*)(off + 48));
                _gl.DrawElementsInstanced(
                    PrimitiveType.Triangles,
                    (uint)IndexCount,
                    DrawElementsType.UnsignedInt,
                    (void*)0,
                    (uint)count);
            }
#else
            _gl.VertexAttribPointer(5, 4, VertexAttribPointerType.Float, false, uStride, (void*)byteOffset);
            _gl.VertexAttribPointer(6, 4, VertexAttribPointerType.Float, false, uStride, (void*)(byteOffset + 16));
            _gl.VertexAttribPointer(7, 4, VertexAttribPointerType.Float, false, uStride, (void*)(byteOffset + 32));
            _gl.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, uStride, (void*)(byteOffset + 48));
            _gl.DrawElementsInstanced(
                PrimitiveType.Triangles,
                (uint)IndexCount,
                DrawElementsType.UnsignedInt,
                (void*)0,
                (uint)instanceCount);
#endif
            Profiler.CountDrawCall();
            Profiler.CountTriangles((IndexCount / 3) * instanceCount);
            Game_Engine.Core.Rendering.FrameProfile.CountDraw();
        }
        finally
        {
            _gl.VertexAttribDivisor(5, 0);
            _gl.VertexAttribDivisor(6, 0);
            _gl.VertexAttribDivisor(7, 0);
            _gl.VertexAttribDivisor(8, 0);
            _gl.DisableVertexAttribArray(5);
            _gl.DisableVertexAttribArray(6);
            _gl.DisableVertexAttribArray(7);
            _gl.DisableVertexAttribArray(8);
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        }
    }

    /// <summary>Draw wireframe lines.</summary>
    public unsafe void DrawWireframe()
    {
        if (LineIndexCount <= 0) return;
        _gl.BindVertexArray(VAO);
        // Rebind line EBO temporarily
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _lineEBO);
        _gl.DrawElements(PrimitiveType.Lines, (uint)LineIndexCount, DrawElementsType.UnsignedInt, null);
        // Restore tri EBO
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, EBO);
    }

    public void Dispose()
    {
        _gl.DeleteVertexArray(VAO);
        _gl.DeleteBuffer(VBO);
        _gl.DeleteBuffer(EBO);
        _gl.DeleteBuffer(_lineEBO);
        VAO = VBO = EBO = 0;
        IndexCount = 0;
        LineIndexCount = 0;
        _vertexBytes = _indexBytes = _lineBytes = 0;
        GpuMemoryStats.ReleaseMesh(this);
    }
}
