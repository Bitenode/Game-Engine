using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Game_Engine.Core;
using Game_Engine.Core.Editor;
using Game_Engine.Core.Importers;
using Game_Engine.Core.SaveSystem;
using Xunit;

namespace Engine.Tests;

[MovedFrom("OldGame.Widgets.OldWidget")]
public sealed class PipelineMovedWidget : Behavior
{
    [Persist] public int Count { get; set; }
}

public sealed class PipelineRenamedField : Behavior
{
    [Persist, FormerlySerializedAs("hp")]
    public int Health { get; set; }
}

/// <summary>Serialization robustness, build staging, cooked assets, saves, recovery and script filtering.</summary>
[Collection("EngineStaticState")]
public sealed class PipelineHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public PipelineHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EnginePipeline_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SaveManager.SavesDirectoryOverride = null;
        CookedAssets.Reset();
        SceneService.Clear();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    string Write(string relative, string text)
    {
        var path = Path.Combine(_tempDir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    // ---------------------------------------------------------------- serialization

    [Fact]
    public void MissingBehavior_PreservesTypeAndDataThroughRoundTrip()
    {
        const string json = """
            {
              "name": "Holder",
              "behaviors": [
                { "type": "Gone.Namespace.DeletedScript, GameScripts", "properties": { "Speed": 4.5, "Label": "keep me" } }
              ]
            }
            """;
        var go = SceneSerialization.DeserializeGameObjectFromJson(json);
        Assert.NotNull(go);
        var missing = Assert.Single(go!.Behaviors.OfType<MissingBehavior>());
        Assert.Equal("Gone.Namespace.DeletedScript", missing.MissingTypeDisplayName);
        Assert.Contains("Speed", missing.PreservedPropertyNames);

        var back = SceneSerialization.SerializeGameObjectToJson(go, includeAll: true);
        Assert.Contains("Gone.Namespace.DeletedScript, GameScripts", back);
        Assert.Contains("keep me", back);
        Assert.Contains("4.5", back);
    }

    [Fact]
    public void FormerlySerializedAs_ReadsOldKey()
    {
        var type = typeof(PipelineRenamedField).AssemblyQualifiedName;
        var json = $$"""
            { "name": "R", "behaviors": [ { "type": "{{type}}", "properties": { "hp": 42 } } ] }
            """;
        var go = SceneSerialization.DeserializeGameObjectFromJson(json);
        Assert.Equal(42, go!.Behaviors.OfType<PipelineRenamedField>().Single().Health);
    }

    [Fact]
    public void MovedFrom_ResolvesOldTypeName()
    {
        const string json = """
            { "name": "M", "behaviors": [ { "type": "OldGame.Widgets.OldWidget, OldGame", "properties": { "Count": 7 } } ] }
            """;
        var go = SceneSerialization.DeserializeGameObjectFromJson(json);
        Assert.Equal(7, go!.Behaviors.OfType<PipelineMovedWidget>().Single().Count);
    }

    [Fact]
    public void CorruptScene_FallsBackToBak_AndNewerFormatSavesToSibling()
    {
        var scene = Write("Scenes/Main.scene", "{ \"version\": 2, \"root\": [ { \"name\": \"Good\" } ] }");
        File.Copy(scene, scene + ".bak");
        File.WriteAllText(scene, "{ not json");
        var roots = SceneSerialization.LoadScene(scene);
        Assert.Equal("Good", Assert.Single(roots).Name);

        var newer = Write("Scenes/Future.scene", $"{{ \"version\": {SceneSerialization.CurrentSceneVersion + 5}, \"root\": [] }}");
        var written = SceneSerialization.SaveScene(newer, new[] { new GameObject("X") });
        Assert.NotEqual(Path.GetFullPath(newer), Path.GetFullPath(written));
        Assert.Contains($"(format {SceneSerialization.CurrentSceneVersion})", written);
        Assert.Equal(SceneSerialization.CurrentSceneVersion + 5, Game_Engine.Core.IO.FormatVersionGuard.PeekVersion(newer));
    }

    // ---------------------------------------------------------------- build staging

    [Fact]
    public void StageScenes_RewritesAbsolutePaths_AndPrunesStaleScenes()
    {
        var abs = Path.Combine(_tempDir, "Outside", "rock.png").Replace('\\', '/');
        var src = Write("Project/Assets/Scenes/Level.scene", $"{{ \"version\": 2, \"root\": [ {{ \"name\": \"A\", \"tex\": \"{abs}\" }} ] }}");
        var dataDir = Path.Combine(_tempDir, "Build", "Data");
        Write("Build/Data/Scenes/Removed.scene", "{}");

        var remap = new Dictionary<string, string> { [abs] = "_external/rock.png" };
        int rewritten = BuildContentStager.StageScenes(new[] { src }, dataDir, remap);

        Assert.Equal(1, rewritten);
        var staged = File.ReadAllText(Path.Combine(dataDir, "Scenes", "Level.scene"));
        Assert.Contains("\"_external/rock.png\"", staged);
        Assert.DoesNotContain(abs, staged);
        Assert.False(File.Exists(Path.Combine(dataDir, "Scenes", "Removed.scene")));
    }

    [Fact]
    public void CleanStaleOutputs_RemovesPreviousBuildFiles()
    {
        Write("Data/GameScripts.dll", "x");
        Write("Data/Assets.dll", "x");
        Write("Data/build.json", "{}");
        Write("Data/Scenes/Old.scene", "{}");
        Write("Data/Cooked/manifest.json", "{}");
        Write("Data/keep.txt", "x");
        var dataDir = Path.Combine(_tempDir, "Data");

        BuildContentStager.CleanStaleOutputs(dataDir);

        Assert.False(File.Exists(Path.Combine(dataDir, "GameScripts.dll")));
        Assert.False(File.Exists(Path.Combine(dataDir, "Assets.dll")));
        Assert.False(File.Exists(Path.Combine(dataDir, "build.json")));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "Scenes")));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "Cooked")));
        Assert.True(File.Exists(Path.Combine(dataDir, "keep.txt")));
    }

    [Fact]
    public void DuplicateSceneNames_AreValidationErrors()
    {
        Assert.Equal(new[] { "Level.scene" },
            BuildContentStager.DuplicateSceneNames(new[] { "a/Level.scene", "b/level.scene", "c/Menu.scene" }));

        var a = Write("P/Assets/A/Level.scene", "{ \"version\": 2, \"root\": [] }");
        var b = Write("P/Assets/B/Level.scene", "{ \"version\": 2, \"root\": [] }");
        var proj = new Project { Id = Guid.NewGuid(), Name = "V", RootPath = Path.Combine(_tempDir, "P") };
        var issues = ProjectValidator.ValidateForBuild(proj, new[] { a, b }, null);
        Assert.Contains(issues, i => i.Severity == ProjectValidator.Severity.Error && i.Message.Contains("Level.scene"));
    }

    [Fact]
    public void Collector_IgnoresScriptPathPrefixes_AndTheAssetsFolderItself()
    {
        var scene = Write("P/Assets/Scenes/Level.scene", "{ \"version\": 2, \"root\": [ { \"name\": \"A\" } ] }");
        var unused = Path.GetFullPath(Write("P/Assets/Unused/big.png", "x"));
        var pack = Path.GetFullPath(Write("P/Assets/Pack/sound.wav", "x"));
        var audio = Path.GetFullPath(Write("P/Assets/Audio/hit.wav", "x"));
        Write("P/Assets/Scripts/Paths.cs",
            "class Paths { string a = \"Assets/\"; string b = \"Assets/Pack/\"; string c = \"Assets/Audio\"; }");
        var proj = new Project { Id = Guid.NewGuid(), Name = "C", RootPath = Path.Combine(_tempDir, "P") };

        var result = BuildAssetCollector.Collect(proj, new[] { scene });

        Assert.DoesNotContain(unused, result.Files);
        Assert.DoesNotContain(pack, result.Files);
        Assert.Contains(audio, result.Files);
        Assert.Contains("Assets/Audio", result.Reasons[audio]);
    }

    [Fact]
    public void Collector_ShipsHdrSkiesAndCubeLuts_AndReportsMissingOnes()
    {
        var hdr = Path.GetFullPath(Write("P/Assets/Sky/studio.hdr", "#?RADIANCE"));
        var lut = Path.GetFullPath(Write("P/Assets/Luts/look.cube", "LUT_3D_SIZE 2"));
        var goneAbs = Path.Combine(_tempDir, "Elsewhere", "old.cube").Replace('\\', '/');
        var scene = Write("P/Assets/Scenes/Level.scene", $$"""
            { "version": 2, "root": [ { "name": "A", "behaviors": [
              { "type": "Game_Engine.Core.Component.Skybox", "properties": { "HdriPath": "Assets/Sky/studio.hdr" } },
              { "type": "Game_Engine.Core.Component.PostProcessVolume", "properties": { "LutPath": "Assets/Luts/look.cube" } },
              { "type": "Game_Engine.Core.Component.Skybox", "properties": { "HdriPath": "Assets/Sky/gone.hdr" } },
              { "type": "Game_Engine.Core.Component.PostProcessVolume", "properties": { "LutPath": "Assets/Luts/gone.cube" } },
              { "type": "Game_Engine.Core.Component.PostProcessVolume", "properties": { "LutPath": "{{goneAbs}}" } },
              { "type": "Game_Engine.Core.Component.Skybox", "properties": { "TexturePath": "Assets/Tex/gone.png" } }
            ] } ] }
            """);
        var proj = new Project { Id = Guid.NewGuid(), Name = "L", RootPath = Path.Combine(_tempDir, "P") };

        var result = BuildAssetCollector.Collect(proj, new[] { scene });

        Assert.Contains(".hdr", BuildAssetCollector.KnownAssetExtensions);
        Assert.Contains(".cube", BuildAssetCollector.KnownAssetExtensions);
        Assert.Contains(hdr, result.Files);
        Assert.Contains(lut, result.Files);
        Assert.Contains("Assets/Sky/gone.hdr", result.Unresolved);
        Assert.Contains("Assets/Luts/gone.cube", result.Unresolved);
        Assert.Contains(goneAbs, result.Unresolved);
        // Missing relative paths of other types are still not reported.
        Assert.DoesNotContain("Assets/Tex/gone.png", result.Unresolved);

        var reportPath = Path.Combine(_tempDir, "Out", "BuildAssetsReport.txt");
        BuildAssetCollector.WriteReport(result, reportPath);
        var report = File.ReadAllText(reportPath);
        Assert.Contains("Missing: 3 referenced file(s)", report);
        Assert.Contains("Assets/Luts/gone.cube  <-  scene Assets/Scenes/Level.scene", report);
        Assert.Contains("Assets/Sky/gone.hdr", report);
        Assert.Contains(hdr, report);
        Assert.Contains(lut, report);
    }

    [Fact]
    public void ValidateForBuild_ReportsUnknownComponentAndNewerFormat()
    {
        var bad = Write("P/Assets/Bad.scene",
            "{ \"version\": 2, \"root\": [ { \"name\": \"O\", \"behaviors\": [ { \"type\": \"No.Such.Type, Nowhere\" } ] } ] }");
        var future = Write("P/Assets/Future.scene", $"{{ \"version\": {SceneSerialization.CurrentSceneVersion + 1}, \"root\": [] }}");
        var proj = new Project { Id = Guid.NewGuid(), Name = "V", RootPath = Path.Combine(_tempDir, "P") };

        var issues = ProjectValidator.ValidateForBuild(proj, new[] { bad, future }, null);

        Assert.Contains(issues, i => i.Severity == ProjectValidator.Severity.Error && i.Message.Contains("No.Such.Type"));
        Assert.Contains(issues, i => i.Severity == ProjectValidator.Severity.Error && i.Source == "Future.scene");
    }

    [Fact]
    public void PakEntries_IncludeExternalFilesUnderExternalFolder()
    {
        var assets = Path.Combine(_tempDir, "Assets");
        var inside = Write("Assets/Tex/a.png", "a");
        var outside = Write("Elsewhere/b.png", "b");
        var collected = new BuildAssetCollector.Result();
        collected.Files.Add(inside);
        collected.External.Add((outside, "_external/b.png"));

        var entries = BuildContentStager.PakEntries(collected, assets);

        Assert.Contains(entries, e => e.Entry == "Tex/a.png" && e.Source == inside);
        Assert.Contains(entries, e => e.Entry == "_external/b.png" && e.Source == outside);
    }

    // ---------------------------------------------------------------- integrity and cooked assets

    [Fact]
    public void VerifyIntegrity_RejectsModifiedFiles_AndAcceptsBuildsWithoutHashes()
    {
        var dll = Write("Data/GameScripts.dll", "original");
        var hash = PlayerBootstrap.ComputeSha256(dll);
        var cfgPath = Write("Data/build.json", JsonSerializer.Serialize(new { product = "G", hashes = new Dictionary<string, string> { ["GameScripts.dll"] = hash } }));
        PlayerBootstrap.VerifyIntegrity(PlayerBootstrap.ReadConfig(cfgPath));

        var tamperedDir = Path.Combine(_tempDir, "Tampered");
        Write("Tampered/GameScripts.dll", "changed");
        var tamperedCfg = Write("Tampered/build.json", JsonSerializer.Serialize(new { hashes = new Dictionary<string, string> { ["GameScripts.dll"] = hash } }));
        Assert.Throws<PlayerBootstrap.IntegrityException>(() => PlayerBootstrap.VerifyIntegrity(PlayerBootstrap.ReadConfig(tamperedCfg)));

        var legacyCfg = Write("Legacy/build.json", "{ \"product\": \"Old\" }");
        PlayerBootstrap.VerifyIntegrity(PlayerBootstrap.ReadConfig(legacyCfg));
    }

    [Fact]
    public void CookedAssets_FindsMatchingSourceOnly()
    {
        var projectRoot = Path.Combine(_tempDir, "Extracted");
        var model = Write("Extracted/Assets/Models/crate.obj", "v 0 0 0\n");
        var dataDir = Path.Combine(_tempDir, "Data");
        var key = CookedAssets.RelativeKey(projectRoot, model);
        var hash = CookedAssets.HashFile(model);
        var fileName = CookedAssets.ComputeMeshFileName(key, hash, "flags");
        Assert.Equal(fileName, CookedAssets.ComputeMeshFileName(key.ToUpperInvariant(), hash, "flags"));
        Write("Data/Cooked/Meshes/" + fileName, "cooked");

        var manifest = new CookedAssets.Manifest();
        manifest.Meshes[key] = new CookedAssets.MeshEntry { File = "Meshes/" + fileName, Hash = hash, Size = new FileInfo(model).Length, Flags = "flags" };
        CookedAssets.WriteManifest(Path.Combine(dataDir, CookedAssets.FolderName), manifest);
        CookedAssets.Load(dataDir, projectRoot);

        Assert.True(CookedAssets.TryGetMeshFile(model, "flags", out var cooked));
        Assert.EndsWith(fileName, cooked);
        Assert.False(CookedAssets.TryGetMeshFile(model, "other-flags", out _));

        File.WriteAllText(model, "v 0 0 0\nv 1 1 1\n");
        Assert.False(CookedAssets.TryGetMeshFile(model, "flags", out _));
    }

    // ---------------------------------------------------------------- saves

    [Fact]
    public void DeleteSlot_RemovesBackupAndTempFiles()
    {
        var dir = Path.Combine(_tempDir, "Saves");
        SaveManager.SavesDirectoryOverride = dir;
        Write("Saves/slot_3.json", "{}");
        Write("Saves/slot_3.json.bak", "{}");
        Write("Saves/slot_3.json.tmp.0badf00d", "{}");
        Write("Saves/slot_4.json", "{}");

        Assert.True(SaveManager.DeleteSlot(3));

        Assert.False(File.Exists(Path.Combine(dir, "slot_3.json")));
        Assert.False(File.Exists(Path.Combine(dir, "slot_3.json.bak")));
        Assert.False(File.Exists(Path.Combine(dir, "slot_3.json.tmp.0badf00d")));
        Assert.True(File.Exists(Path.Combine(dir, "slot_4.json")));
    }

    [Fact]
    public void SaveVersion1_MigratesToCurrent()
    {
        var data = SaveManager.ParseSaveJson("""
            { "slotId": 1, "version": 1, "sceneName": "Main", "entries": [ { "saveId": "p", "data": { "hp": 3 } } ] }
            """);
        Assert.NotNull(data);
        Assert.Equal("Main", data!.SceneName);
        Assert.Single(data.Entries);
        Assert.Empty(data.Spawned);
        Assert.Empty(data.Destroyed);
    }

    [Fact]
    public void LegacySaves_AreCopiedOnce()
    {
        var legacy = Path.Combine(_tempDir, "Legacy");
        var fresh = Path.Combine(_tempDir, "PerGame");
        Write("Legacy/slot_1.json", "{}");
        Write("Legacy/slot_1.json.bak", "{}");
        Write("Legacy/slot_1.json.tmp.12345678", "{}");

        Assert.Equal(2, SaveManager.MigrateLegacySaves(legacy, fresh));
        Assert.True(File.Exists(Path.Combine(fresh, "slot_1.json")));
        Assert.True(File.Exists(Path.Combine(legacy, "slot_1.json")));
        Assert.False(File.Exists(Path.Combine(fresh, "slot_1.json.tmp.12345678")));

        File.Delete(Path.Combine(fresh, "slot_1.json"));
        Assert.Equal(0, SaveManager.MigrateLegacySaves(legacy, fresh));
        Assert.False(File.Exists(Path.Combine(fresh, "slot_1.json")));
    }

    [Fact]
    public void GameIdentity_SanitizesFolderAndExecutableNames()
    {
        Assert.Equal("MyGame", GameIdentity.SanitizeExecutableName("My Game"));
        Assert.Equal("Game", GameIdentity.SanitizeExecutableName("   "));
        Assert.DoesNotContain(':', GameIdentity.SanitizeFolderName("Bad:Name?", "Fallback"));
        Assert.Equal("Fallback", GameIdentity.SanitizeFolderName("", "Fallback"));
    }

    // ---------------------------------------------------------------- recovery

    [Fact]
    public void Recovery_OnlyOffersCopiesNewerThanTheScene()
    {
        var recovery = Path.Combine(_tempDir, "Recovery");
        var scene = Write("Scenes/Main.scene", "{}");
        File.SetLastWriteTimeUtc(scene, DateTime.UtcNow.AddMinutes(-10));
        SceneRecovery.WriteFiles(recovery, scene, "{ \"version\": 2, \"root\": [] }", "autosave");
        SceneRecovery.WriteFiles(recovery, null, "{ \"version\": 2, \"root\": [] }", "crash");

        var pending = SceneRecovery.FindPendingIn(recovery);
        Assert.Equal(2, pending.Count);
        Assert.Contains(pending, e => e.ScenePath == scene && e.Reason == "autosave");

        File.SetLastWriteTimeUtc(scene, DateTime.UtcNow.AddMinutes(10));
        pending = SceneRecovery.FindPendingIn(recovery);
        Assert.Single(pending);
        Assert.Null(pending[0].ScenePath);
    }

    // ---------------------------------------------------------------- scripts

    [Fact]
    public void ScriptCollection_DedupesByFullyQualifiedType_NotFileName()
    {
        var root = Path.Combine(_tempDir, "Assets");
        Write("Assets/Scripts/Mover.cs", "namespace A { public class Mover {} }");
        Write("Assets/Standard Assets/Scripts/Mover.cs", "namespace A { public class Mover {} }");
        Write("Assets/Other/Mover.cs", "namespace B { public class Mover {} }");

        var files = ScriptCompiler.CollectProjectCsFiles(new[] { root });

        Assert.Equal(2, files.Count);
        Assert.Contains(files, f => f.Replace('\\', '/').EndsWith("Assets/Scripts/Mover.cs"));
        Assert.Contains(files, f => f.Replace('\\', '/').EndsWith("Other/Mover.cs"));
    }

    [Fact]
    public void PlayerBuildExclusion_UsesSyntaxNotText()
    {
        var root = Path.Combine(_tempDir, "Assets");
        var commented = Write("Assets/Game/Commented.cs", "// using Game_Engine.Core.Editor;\nnamespace G { public class Commented { string s = \"Game_Engine.Views\"; } }");
        var editorOnly = Write("Assets/Game/Tool.cs", "using Game_Engine.Core.Editor;\nnamespace G { public class Tool {} }");
        var qualified = Write("Assets/Game/Qualified.cs", "namespace G { public class Q { void M() { Game_Engine.Core.Editor.BuildContentStager.DuplicateSceneNames(null); } } }");

        Assert.False(ScriptCompiler.IsExcludedFromPlayerBuild(commented));
        Assert.True(ScriptCompiler.IsExcludedFromPlayerBuild(editorOnly));
        Assert.True(ScriptCompiler.IsExcludedFromPlayerBuild(qualified));

        var excluded = new List<string>();
        var kept = ScriptCompiler.CollectProjectCsFiles(new[] { root }, playerBuild: true, excluded);
        Assert.Single(kept);
        Assert.Equal(2, excluded.Count);
    }

    [Fact]
    public void EditorScripts_AreStaleOnlyWhenSourcesAreNewerThanTheDll()
    {
        var cs = Write("Assets/Game/Mover.cs", "public class Mover {}");
        var dllDir = Path.Combine(_tempDir, "Builds", "EditorScripts");
        Directory.CreateDirectory(dllDir);
        ProjectService.SetRuntime(new Project { Id = Guid.NewGuid(), Name = "StaleScripts", RootPath = _tempDir });
        try
        {
            Assert.False(ScriptCompiler.HasCompiledEditorScripts());
            Assert.True(ScriptCompiler.AreEditorScriptsStale());

            var dll = Path.Combine(dllDir, "EditorScripts_test.dll");
            File.WriteAllText(dll, "dll");
            File.SetLastWriteTimeUtc(cs, DateTime.UtcNow.AddMinutes(-10));
            File.SetLastWriteTimeUtc(dll, DateTime.UtcNow.AddMinutes(-5));
            Assert.True(ScriptCompiler.HasCompiledEditorScripts());
            Assert.False(ScriptCompiler.AreEditorScriptsStale());

            File.SetLastWriteTimeUtc(cs, DateTime.UtcNow);
            Assert.True(ScriptCompiler.AreEditorScriptsStale());
        }
        finally
        {
            ProjectService.Close();
        }
    }

    // ---------------------------------------------------------------- logging

    [Fact]
    public void FileLogger_KeepsEveryErrorUnderLoad()
    {
        if (FileLogger.CurrentLogFilePath != null) return; // a host already owns the logger
        var logs = Path.Combine(_tempDir, "Logs");
        FileLogger.ResetDroppedCountForTests();
        FileLogger.Start(logs, "pipeline-test");
        string? path = FileLogger.CurrentLogFilePath;
        try
        {
            for (int i = 0; i < FileLogger.MaxQueuedLines * 3; i++)
            {
                Log.Warning($"pipeline-noise {i}");
                if (i % 500 == 0) Log.Error($"pipeline-error {i / 500}");
            }
        }
        finally
        {
            FileLogger.Shutdown();
        }
        Assert.NotNull(path);
        var text = File.ReadAllText(path!);
        int expectedErrors = (FileLogger.MaxQueuedLines * 3 + 499) / 500;
        for (int e = 0; e < expectedErrors; e++)
            Assert.Contains($"pipeline-error {e}" + Environment.NewLine, text);
        if (FileLogger.DroppedLineCount > 0)
            Assert.Contains("log line(s) were dropped", text);
    }

    // ---------------------------------------------------------------- smoke args

    [Fact]
    public void SmokeArgs_ParseFramesStrictAndPath()
    {
        var cfg = Write("Data/build.json", "{}");
        var opts = PlayerSmokeRunner.TryParseArgs(new[] { "--smoke", "30", "--smoke-strict", cfg });
        Assert.NotNull(opts);
        Assert.Equal(30, opts!.Frames);
        Assert.True(opts.Strict);
        Assert.Equal(Path.GetFullPath(cfg), opts.BuildJsonPath);
        Assert.Null(PlayerSmokeRunner.TryParseArgs(new[] { cfg }));
    }

    [Fact]
    public void SmokeRunner_FailsWhenBuildJsonIsMissing()
    {
        var output = new StringWriter();
        var result = PlayerSmokeRunner.Run(new PlayerSmokeRunner.Options
        {
            BuildJsonPath = Path.Combine(_tempDir, "nope", "build.json"),
            Frames = 1,
            Output = output
        });
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("[Smoke] FAILED", output.ToString());
    }
}
