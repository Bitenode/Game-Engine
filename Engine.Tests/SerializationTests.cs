using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Game_Engine.Core;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Component;
using Game_Engine.Core.Input;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.ShaderGraph;
using Xunit;

namespace Engine.Tests;

[CollectionDefinition("EngineStaticState", DisableParallelization = true)]
public sealed class EngineStaticStateCollection { }

[Collection("EngineStaticState")]
public sealed class SerializationTests : IDisposable
{
    private readonly string _tempDir;

    public SerializationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EngineTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        Prefab.ClearCache();
    }

    public void Dispose()
    {
        SceneService.Clear();
        Prefab.ClearCache();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Scene_RoundTrip_PreservesHierarchyTransformAndExplicitGeneratedFiltering()
    {
        var root = new GameObject("RootObj")
        {
            Tag = "Player",
            Layer = 3
        };
        root.Transform.Position = new Vector3(1.5, 2.5, -3.25);
        root.Transform.Rotation = new Vector3(10, 45, 0);
        root.Transform.Scale = new Vector3(2, 2, 2);

        var userGrass = new GameObject("Grass"); // User object without IsRuntimeGenerated must NOT be dropped
        root.AddChild(userGrass);

        var generatedChunk = new GameObject("RuntimeChunk") { IsRuntimeGenerated = true };
        root.AddChild(generatedChunk);

        var box = new BoxCollider { Size = new Vector3(3, 4, 5) };
        root.AddBehavior(box);

        var scenePath = Path.Combine(_tempDir, "test.scene");
        SceneSerialization.SaveScene(scenePath, new[] { root });

        var loaded = SceneSerialization.LoadScene(scenePath);
        Assert.Single(loaded);
        var lRoot = loaded[0];
        Assert.Equal("RootObj", lRoot.Name);
        Assert.Equal("Player", lRoot.Tag);
        Assert.Equal(3, lRoot.Layer);
        Assert.Equal(1.5, lRoot.Transform.Position.X, 4);
        Assert.Equal(2.5, lRoot.Transform.Position.Y, 4);
        Assert.Equal(-3.25, lRoot.Transform.Position.Z, 4);

        // User-created "Grass" preserved; IsRuntimeGenerated child excluded
        Assert.Single(lRoot.Children);
        Assert.Equal("Grass", lRoot.Children[0].Name);

        var loadedBox = lRoot.Behaviors.OfType<BoxCollider>().FirstOrDefault();
        Assert.NotNull(loadedBox);
        Assert.Equal(3, loadedBox!.Size.X, 4);
        Assert.Equal(4, loadedBox.Size.Y, 4);
        Assert.Equal(5, loadedBox.Size.Z, 4);
    }

    [Fact]
    public void Scene_FutureVersion_LogsWarningAndStillLoads()
    {
        var root = new GameObject("FutureObj");
        var scenePath = Path.Combine(_tempDir, "future.scene");
        SceneSerialization.SaveScene(scenePath, new[] { root });

        var node = JsonNode.Parse(File.ReadAllText(scenePath))!.AsObject();
        node.Remove("Version");
        node["version"] = SceneSerialization.CurrentSceneVersion + 10;
        File.WriteAllText(scenePath, node.ToJsonString());

        var warnings = new List<string>();
        EventHandler<LogItem> handler = (_, item) =>
        {
            if (item.Severity == LogSeverity.Warning) warnings.Add(item.Message);
        };
        Log.Logged += handler;
        try
        {
            var loaded = SceneSerialization.LoadScene(scenePath);
            Assert.Single(loaded);
            Assert.Equal("FutureObj", loaded[0].Name);
            Assert.Contains(warnings, w => w.Contains("format version", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Log.Logged -= handler;
        }
    }

    [Fact]
    public void Prefab_RoundTrip_WritesVersionAndRecoversFromBackup()
    {
        var go = new GameObject("Hero");
        go.Transform.Position = new Vector3(4, 5, 6);
        go.AddChild(new GameObject("Weapon"));

        var prefabPath = Path.Combine(_tempDir, "hero.prefab");
        var prefab = Prefab.CreateFrom(go, prefabPath);
        prefab.Save();

        var doc = JsonNode.Parse(File.ReadAllText(prefabPath))!.AsObject();
        Assert.Equal(Prefab.CurrentFormatVersion, doc["version"]!.GetValue<int>());

        // Save a second time so .bak exists, then truncate primary file to 0 bytes
        prefab.Save();
        Assert.True(File.Exists(prefabPath + ".bak"));
        File.WriteAllText(prefabPath, "");
        Prefab.ClearCache();

        var loaded = Prefab.Load(prefabPath);
        Assert.NotNull(loaded);
        Assert.Equal("Hero", loaded!.Name);

        var inst = loaded.Instantiate();
        Assert.NotNull(inst);
        Assert.Equal("Hero", inst!.Name);
        Assert.Single(inst.Children);
        Assert.Equal("Weapon", inst.Children[0].Name);
    }

    [Fact]
    public void BiomeGraph_RoundTrip_WritesVersionAndPreservesNodesAndConnections()
    {
        var g = BiomeGraph.CreateDefault();
        int origNodes = g.Nodes.Count;
        int origConns = g.Connections.Count;

        var path = Path.Combine(_tempDir, "test.biomegraph");
        g.SaveToFile(path);

        var doc = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal(BiomeGraph.CurrentFormatVersion, doc["version"]!.GetValue<int>());

        var loaded = BiomeGraph.LoadFromFile(path);
        Assert.Equal(origNodes, loaded.Nodes.Count);
        Assert.Equal(origConns, loaded.Connections.Count);
    }

    [Fact]
    public void BiomeGraphSmokeChecks_PassWithoutGpu()
    {
        string report = BiomeGraphSmokeChecks.RunAll();
        Assert.DoesNotContain("FAIL ", report);
        Assert.Contains("PASS ", report);
    }

    [Fact]
    public void ShaderGraph_RoundTrip_WritesVersionAndPreservesNodesAndConnections()
    {
        var sg = new ShaderGraph { Name = "TestSurface" };
        var color = new ColorNode { EditorX = 100, EditorY = 150, R = 0.25f, G = 0.5f, B = 0.75f, A = 1f };
        sg.Nodes.Add(color);
        var outPort = color.Outputs[0];
        var inPort = sg.Output.Inputs[0];
        sg.Connect(outPort, inPort);

        var path = Path.Combine(_tempDir, "test.shadergraph");
        sg.SaveToFile(path);

        var doc = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal(ShaderGraph.CurrentFormatVersion, doc["version"]!.GetValue<int>());

        var loaded = ShaderGraph.LoadFromFile(path);
        Assert.Equal("TestSurface", loaded.Name);
        Assert.Equal(sg.Nodes.Count, loaded.Nodes.Count);
        Assert.Equal(sg.Connections.Count, loaded.Connections.Count);
    }

    [Fact]
    public void MaterialAsset_And_ShaderAsset_PublicFields_RoundTrip()
    {
        var shaderPath = Path.Combine(_tempDir, "standard.shader");
        var sa = new ShaderAsset
        {
            Name = "StandardLit",
            Technique = "Lit/Standard",
            Properties = new List<ShaderPropertyDecl>
            {
                new()
                {
                    Name = "_BaseColor",
                    Type = ShaderPropType.Color,
                    Default = new[] { 1f, 0.5f, 0.25f, 1f },
                    Tooltip = "Albedo tint"
                },
                new()
                {
                    Name = "_Roughness",
                    Type = ShaderPropType.Range,
                    Min = 0f,
                    Max = 1f,
                    Default = new[] { 0.4f }
                }
            }
        };
        ShaderAsset.Save(shaderPath, sa);
        var loadedShader = ShaderAsset.Load(shaderPath);
        Assert.NotNull(loadedShader);
        Assert.Equal(ShaderAsset.CurrentFormatVersion, loadedShader.Version);
        Assert.Equal("StandardLit", loadedShader.Name);
        Assert.Equal("Lit/Standard", loadedShader.Technique);
        Assert.Equal(2, loadedShader.Properties.Count);
        Assert.Equal("_BaseColor", loadedShader.Properties[0].Name);
        Assert.Equal(0.5f, loadedShader.Properties[0].Default[1], 4);
        Assert.Equal(1f, loadedShader.Properties[1].Max, 4);

        var matPath = Path.Combine(_tempDir, "brick.material");
        var ma = new MaterialAsset
        {
            Name = "BrickMat",
            ShaderPath = "Assets/Shaders/standard.shader"
        };
        ma.Properties["_BaseColor"] = new MaterialPropertyValue
        {
            Type = ShaderPropType.Color,
            Floats = new[] { 0.8f, 0.2f, 0.1f, 1f }
        };
        ma.Properties["_UseDetail"] = new MaterialPropertyValue
        {
            Type = ShaderPropType.Bool,
            Bool = true
        };
        ma.Properties["_MainTex"] = new MaterialPropertyValue
        {
            Type = ShaderPropType.Texture2D,
            TexturePath = "Assets/Textures/brick.png"
        };

        MaterialAsset.Save(matPath, ma);
        var loadedMat = MaterialAsset.Load(matPath);
        Assert.NotNull(loadedMat);
        Assert.Equal(MaterialAsset.CurrentFormatVersion, loadedMat.Version);
        Assert.Equal("BrickMat", loadedMat.Name);
        Assert.Equal("Assets/Shaders/standard.shader", loadedMat.ShaderPath);
        Assert.Equal(3, loadedMat.Properties.Count);
        Assert.Equal(0.8f, loadedMat.Properties["_BaseColor"].Floats[0], 4);
        Assert.True(loadedMat.Properties["_UseDetail"].Bool);
        Assert.Equal("Assets/Textures/brick.png", loadedMat.Properties["_MainTex"].TexturePath);
    }

    [Fact]
    public void InputBindings_CorruptJson_BacksUpAndFallsBackWithoutThrowing()
    {
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "TestProj",
            RootPath = _tempDir
        });

        Input.ResetToEngineDefaults();
        string savedPath = Input.SaveBindingsToProject();
        Assert.True(File.Exists(savedPath));
        Assert.Contains("\"version\"", File.ReadAllText(savedPath));

        // Corrupt the bindings JSON
        File.WriteAllText(savedPath, "{ not valid json !!!");

        bool loaded = Input.TryLoadBindingsFromProject();
        Assert.False(loaded);

        var backups = Directory.GetFiles(Path.GetDirectoryName(savedPath)!, "input.bindings.json.corrupt.*.bak");
        Assert.NotEmpty(backups);
    }
}
