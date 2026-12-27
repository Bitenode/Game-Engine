using System.Numerics;
using Game_Engine.Core;
using Game_Engine.Core.Importers;
using Game_Engine.Core.Rendering.GPU;
using Xunit;
using Mesh = Game_Engine.Core.Mesh;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace Engine.Tests;

public class TangentGenerationTests
{
    const float Eps = 1e-4f;

    static Vector3 Xyz(Vector4 t) => new(t.X, t.Y, t.Z);

    static void AssertUnitOrthogonal(Vector4 t, Vector3 n)
    {
        Assert.InRange(Xyz(t).Length(), 1f - Eps, 1f + Eps);
        Assert.InRange(Vector3.Dot(Xyz(t), n), -Eps, Eps);
        Assert.True(t.W == 1f || t.W == -1f, $"w must be ±1, was {t.W}");
    }

    static void AssertNear(Vector3 expected, Vector3 actual, float eps = Eps)
        => Assert.True(Vector3.Distance(expected, actual) < eps, $"expected {expected}, got {actual}");

    [Fact]
    public void PlanarQuad_StandardUVs_TangentIsPlusX_SignPositive()
    {
        var mesh = Mesh.CreateQuadXY();
        var tangents = mesh.EnsureTangents();

        Assert.NotNull(tangents);
        Assert.Equal(mesh.Vertices.Length, tangents!.Length);
        foreach (var t in tangents)
        {
            AssertNear(Vector3.UnitX, Xyz(t));
            Assert.Equal(1f, t.W);
            // Bitangent = w * cross(N, T) follows +V (+Y here), the direction CotangentFrame uses.
            AssertNear(Vector3.UnitY, t.W * Vector3.Cross(Vector3.UnitZ, Xyz(t)));
        }
    }

    [Fact]
    public void MirroredU_FlipsTangentAndSign()
    {
        var mesh = Mesh.CreateQuadXY(u0: 1f, u1: 0f);
        var tangents = mesh.EnsureTangents()!;

        foreach (var t in tangents)
        {
            AssertNear(-Vector3.UnitX, Xyz(t));
            Assert.Equal(-1f, t.W);
            AssertNear(Vector3.UnitY, t.W * Vector3.Cross(Vector3.UnitZ, Xyz(t)));
        }
    }

    [Fact]
    public void Cube_EveryFaceGetsOrthonormalRightHandedFrame()
    {
        var mesh = Mesh.CreateCube();
        var tangents = mesh.EnsureTangents()!;
        for (int i = 0; i < tangents.Length; i++)
        {
            AssertUnitOrthogonal(tangents[i], mesh.Normals![i]);
            Assert.Equal(1f, tangents[i].W);
        }
    }

    /// <summary>
    /// Two triangles in the XZ plane (normal +Y) share the edge v0–v2. Triangle A maps U along +X,
    /// triangle B along (1,0,1); both map V along +Z, so they share handedness and their tangents average.
    /// </summary>
    [Fact]
    public void SharedVertices_AverageNeighbouringTriangleTangents()
    {
        var verts = new[]
        {
            new Vector3(0, 0, 0),  // v0 shared
            new Vector3(1, 0, 0),  // v1 only A
            new Vector3(0, 0, 1),  // v2 shared
            new Vector3(-1, 0, 0), // v3 only B
        };
        var uvs = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(-1, 1) };
        var normals = Enumerable.Repeat(Vector3.UnitY, 4).ToArray();
        int[] tris = { 0, 2, 1, 0, 3, 2 };

        var t = MeshTangents.Generate(verts, normals, uvs, tris);

        var tA = Vector3.UnitX;
        var tB = Vector3.Normalize(new Vector3(1, 0, 1));
        AssertNear(tA, Xyz(t[1]));
        AssertNear(tB, Xyz(t[3]));
        foreach (int shared in new[] { 0, 2 })
        {
            AssertUnitOrthogonal(t[shared], Vector3.UnitY);
            var ts = Xyz(t[shared]);
            Assert.True(Vector3.Dot(ts, tA) < 1f - 1e-3f, $"v{shared} should not equal triangle A's tangent: {ts}");
            Assert.True(Vector3.Dot(ts, tB) < 1f - 1e-3f, $"v{shared} should not equal triangle B's tangent: {ts}");
            Assert.True(Vector3.Dot(ts, tA) > Vector3.Dot(tB, tA), $"v{shared} should lie between both tangents: {ts}");
        }
        Assert.All(t, x => Assert.Equal(-1f, x.W)); // U = +X, V = +Z under normal +Y is a left-handed (T, B, N) frame
    }

    [Fact]
    public void SharedVertex_BetweenMirroredTriangles_KeepsDominantSideInsteadOfCancelling()
    {
        // A strip mirrored at x = 0: left half has U increasing towards the seam, right half decreasing.
        var verts = new[]
        {
            new Vector3(-1, 0, 0), new Vector3(0, 0, 0), new Vector3(1, 0, 0),
            new Vector3(-1, 1, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0),
        };
        var uvs = new[]
        {
            new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 0),
            new Vector2(0, 1), new Vector2(1, 1), new Vector2(0, 1),
        };
        var normals = Enumerable.Repeat(Vector3.UnitZ, 6).ToArray();
        int[] tris = { 0, 1, 4, 0, 4, 3, 1, 2, 5, 1, 5, 4 };

        var t = MeshTangents.Generate(verts, normals, uvs, tris);

        AssertNear(Vector3.UnitX, Xyz(t[0]));
        Assert.Equal(1f, t[0].W);
        AssertNear(-Vector3.UnitX, Xyz(t[2]));
        Assert.Equal(-1f, t[2].W);
        AssertUnitOrthogonal(t[1], Vector3.UnitZ);
        AssertUnitOrthogonal(t[4], Vector3.UnitZ);
    }

    [Fact]
    public void DegenerateUVs_ProduceOrthonormalFallback()
    {
        var mesh = Mesh.CreateCube();
        mesh.UVs = new Vector2[mesh.Vertices.Length]; // every UV at the origin
        var tangents = mesh.EnsureTangents()!;

        for (int i = 0; i < tangents.Length; i++)
        {
            Assert.True(float.IsFinite(tangents[i].X) && float.IsFinite(tangents[i].Y) && float.IsFinite(tangents[i].Z));
            AssertUnitOrthogonal(tangents[i], mesh.Normals![i]);
            Assert.Equal(1f, tangents[i].W);
        }
    }

    [Fact]
    public void ZeroAreaTriangle_AndMissingNormals_StayFinite()
    {
        var verts = new[] { new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(2, 0, 0) };
        var uvs = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1) };
        var t = MeshTangents.Generate(verts, null, uvs, new[] { 0, 1, 2 });
        foreach (var x in t)
        {
            Assert.True(float.IsFinite(x.X) && float.IsFinite(x.Y) && float.IsFinite(x.Z) && float.IsFinite(x.W));
            Assert.InRange(Xyz(x).Length(), 1f - Eps, 1f + Eps);
        }
    }

    [Fact]
    public void MeshWithoutUVs_HasNoTangents()
    {
        var mesh = Mesh.CreateQuad();
        Assert.Null(mesh.UVs);
        Assert.Null(mesh.EnsureTangents());
    }

    [Fact]
    public void Tangents_AreGeneratedLazily_AndInvalidatedByGeometryChanges()
    {
        var mesh = Mesh.CreateQuadXY();
        Assert.Null(mesh.Tangents);
        Assert.False(mesh.TangentsRequested);

        var first = mesh.EnsureTangents();
        Assert.Same(first, mesh.Tangents);
        Assert.Same(first, mesh.EnsureTangents());

        mesh.NotifyVerticesChanged();
        Assert.Null(mesh.Tangents);
        var second = mesh.EnsureTangents();
        Assert.NotNull(second);
        Assert.NotSame(first, second);

        mesh.RequestTangents();
        Assert.True(mesh.TangentsRequested);
    }

    [Fact]
    public void ImportedTangentBitangent_SignFollowsBitangentSide()
    {
        Assert.True(MeshTangents.TryFromTangentBitangent(Vector3.UnitZ, new Vector3(2, 0, 0.5f), Vector3.UnitY, out var right));
        AssertNear(Vector3.UnitX, Xyz(right));
        Assert.Equal(1f, right.W);

        Assert.True(MeshTangents.TryFromTangentBitangent(Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitY, out var left));
        Assert.Equal(-1f, left.W);

        Assert.False(MeshTangents.TryFromTangentBitangent(Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitY, out _));
        Assert.False(MeshTangents.TryFromTangentBitangent(Vector3.UnitZ, new Vector3(float.NaN, 0, 0), Vector3.UnitY, out _));
    }

    [Fact]
    public void Transform_MirroringMatrixFlipsSign_RotationKeepsIt()
    {
        var tangents = new[] { new Vector4(1, 0, 0, 1), new Vector4(0, 1, 0, -1) };
        MeshTangents.Transform(tangents, Matrix4x4.CreateScale(-2f, 1f, 1f));
        AssertNear(-Vector3.UnitX, Xyz(tangents[0]));
        Assert.Equal(-1f, tangents[0].W);
        Assert.Equal(1f, tangents[1].W);

        var rotated = new[] { new Vector4(1, 0, 0, 1) };
        MeshTangents.Transform(rotated, Matrix4x4.CreateRotationY(MathF.PI / 2f) * Matrix4x4.CreateTranslation(5, 6, 7));
        AssertNear(new Vector3(0, 0, -1), Xyz(rotated[0]));
        Assert.Equal(1f, rotated[0].W);
    }

    [Fact]
    public void MeshImportCache_RoundTripsTangents_AndBumpedVersion()
    {
        Assert.Equal(2, MeshImportCache.FormatVersion);

        var withTangents = Mesh.CreateCube();
        var expected = withTangents.EnsureTangents()!;
        var without = Mesh.CreateQuadXY();

        var bytes = MeshImportCache.Serialize(new[] { withTangents, without });
        Assert.NotNull(bytes);
        var path = Path.Combine(Path.GetTempPath(), $"tangent_cache_{Guid.NewGuid():N}.gemc");
        try
        {
            File.WriteAllBytes(path, bytes!);
            Assert.True(MeshImportCache.TryReadFile(path, out var meshes, out var error), error);
            Assert.Equal(2, meshes.Count);
            Assert.Equal(expected, meshes[0].Tangents);
            Assert.Null(meshes[1].Tangents);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MeshImportCache_RejectsVersion1Files()
    {
        var bytes = MeshImportCache.Serialize(new[] { Mesh.CreateCube() })!;
        BitConverter.GetBytes(1).CopyTo(bytes, 4); // version follows the 4-byte magic
        var path = Path.Combine(Path.GetTempPath(), $"tangent_cache_v1_{Guid.NewGuid():N}.gemc");
        try
        {
            File.WriteAllBytes(path, bytes);
            Assert.False(MeshImportCache.TryReadFile(path, out _, out var error));
            Assert.Contains("version", error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ModelImporter_RequestsAssimpTangentSpace()
    {
        Assert.True(ModelImporter.DefaultPostProcessSteps.HasFlag(Assimp.PostProcessSteps.CalculateTangentSpace));
    }

    [Fact]
    public void AssimpTangents_MatchGeneratorConvention()
    {
        // Quad in the XY plane facing +Z, U along +X and V along +Y; the right half is mirrored in U.
        var obj = string.Join("\n",
            "v -1 0 0", "v 0 0 0", "v 1 0 0", "v -1 1 0", "v 0 1 0", "v 1 1 0",
            "vt 0 0", "vt 1 0", "vt 0 1", "vt 1 1",
            "vn 0 0 1",
            "f 1/1/1 2/2/1 5/4/1", "f 1/1/1 5/4/1 4/3/1",
            "f 2/2/1 3/1/1 6/3/1", "f 2/2/1 6/3/1 5/4/1");
        var path = Path.Combine(Path.GetTempPath(), $"tangent_quad_{Guid.NewGuid():N}.obj");
        File.WriteAllText(path, obj);
        try
        {
            using var ctx = new Assimp.AssimpContext();
            var scene = ctx.ImportFile(path, ModelImporter.DefaultPostProcessSteps);
            var ai = scene.Meshes[0];

            var mesh = new Mesh(ai.Vertices.Select(v => new Vector3(v.X, v.Y, v.Z)).ToArray(),
                Array.Empty<int>(), ai.GetIndices())
            {
                Normals = ai.Normals.Select(n => new Vector3(n.X, n.Y, n.Z)).ToArray(),
                UVs = ai.TextureCoordinateChannels[0].Select(t => new Vector2(t.X, t.Y)).ToArray(),
            };

            var imported = ModelImporter.ConvertTangents(ai, mesh);
            Assert.NotNull(imported);
            var generated = MeshTangents.Generate(mesh.Vertices, mesh.Normals, mesh.UVs, mesh.TriIndices);
            for (int i = 0; i < imported!.Length; i++)
            {
                // Assimp splits the seam where the generator keeps one side, so compare away from x = 0.
                if (MathF.Abs(mesh.Vertices[i].X) < 0.5f) continue;
                float expectedSign = mesh.Vertices[i].X < 0 ? 1f : -1f;
                Assert.Equal(expectedSign, imported[i].W);
                Assert.Equal(generated[i].W, imported[i].W);
                Assert.True(Vector3.Dot(Xyz(imported[i]), Xyz(generated[i])) > 0.99f,
                    $"vertex {i}: assimp {imported[i]} vs generated {generated[i]}");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GpuMeshTangentLayout_AppendsAfterExistingAttributes()
    {
        Assert.Equal(9u, GPUMesh.TangentLocation);
        Assert.Equal(GPUMesh.StaticStrideBytes + 16, GPUMesh.StaticTangentStrideBytes);
        Assert.Equal(GPUMesh.SkinnedStrideBytes + 16, GPUMesh.SkinnedTangentStrideBytes);
        Assert.Equal(GPUMesh.StaticStrideBytes, GPUMesh.TangentOffsetBytes(skinned: false));
        Assert.Equal(GPUMesh.SkinnedStrideBytes, GPUMesh.TangentOffsetBytes(skinned: true));
    }

    static string Builtin(string path, bool es = false)
        => ShaderPreprocessor.PreprocessBuiltin(path, es ? ShaderCompileOptions.OpenGLES : ShaderCompileOptions.Desktop).Source;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StandardShaders_UseVertexTangentFrame(bool es)
    {
        var vert = Builtin(ShaderSources.Paths.StandardVert, es);
        Assert.Contains("layout(location = 9) in vec4 aTangent;", vert);
        Assert.Contains("out vec4 vWorldTangent;", vert);
        Assert.Contains("vWorldTangent = worldTan;", vert);

        foreach (var frag in new[] { ShaderSources.Paths.StandardFrag, ShaderSources.Paths.GBufferFrag })
        {
            var src = Builtin(frag, es);
            Assert.Contains("in vec4 vWorldTangent;", src);
            Assert.Contains("TangentFrame(N, vec4(vWorldTangent.xyz", src);
        }
    }

    [Fact]
    public void SurfaceShaders_UseVertexTangentOnlyWithGeneratedVertexStage()
    {
        const string surface = "Shader \"T\" { Surface { void surf(in SurfaceInput IN, inout SurfaceOutput OUT) { OUT.Normal = vec3(0.1, 0.0, 1.0); } } }";
        var parsed = ShaderFileParser.Parse(surface);
        foreach (var pass in new[] { ShaderPassType.Forward, ShaderPassType.GBuffer })
        {
            var (v, _, f, _) = ShaderFileParser.GeneratePassSources(parsed, pass);
            Assert.Contains("out vec4 vWorldTangent;", v);
            Assert.Contains("in vec4 vWorldTangent;", f);
            Assert.Contains("TangentFrame(geoN, vWorldTangent", f);
        }

        const string customVertex = "Shader \"T\" { VERTEX { void main() { gl_Position = vec4(0.0); } } Surface { void surf(in SurfaceInput IN, inout SurfaceOutput OUT) { } } }";
        var parsedCustom = ShaderFileParser.Parse(customVertex);
        if (parsedCustom.IsSurfaceShader && !parsedCustom.HasExplicitStages)
        {
            var (_, _, f, _) = ShaderFileParser.GeneratePassSources(parsedCustom, ShaderPassType.Forward);
            Assert.DoesNotContain("vWorldTangent", f);
            Assert.Contains("CotangentFrame(geoN", f);
        }
    }
}
