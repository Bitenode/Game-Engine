using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Diagnostics;
using Game_Engine.Core.Editor;
using Game_Engine.Views;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

public enum HotReloadModeV1 { Idle, Patrol, Attack }
public enum HotReloadModeV2 { Idle, Patrol, Attack, Flee }

public sealed class HotReloadScriptV1 : Behavior
{
    public int Health { get; set; } = 100;
    public float Speed { get; set; } = 5f;
    public bool IsBoss { get; set; }
    public string Title { get; set; } = "Default";
    public Vector3 SpawnOffset { get; set; } = new Vector3(0, 0, 0);
    public SN.Vector3 Velocity { get; set; } = SN.Vector3.Zero;
    public HotReloadModeV1 Mode { get; set; } = HotReloadModeV1.Idle;
    public List<string> Tags { get; set; } = new();
    public int RemovedField { get; set; } = 999;
    public string OldLabel { get; set; } = "";
    public string TypeChangedField { get; set; } = "not-a-number";

    [Persist]
    private int _secretCounter;

    public int SecretCounter
    {
        get => _secretCounter;
        set => _secretCounter = value;
    }
}

public sealed class HotReloadScriptV2 : Behavior
{
    public int Health { get; set; } = 1;
    public float Speed { get; set; } = 1f;
    public bool IsBoss { get; set; }
    public string Title { get; set; } = "Fresh";
    public Vector3 SpawnOffset { get; set; } = new Vector3(0, 0, 0);
    public SN.Vector3 Velocity { get; set; } = SN.Vector3.Zero;
    public HotReloadModeV2 Mode { get; set; } = HotReloadModeV2.Idle;
    public List<string> Tags { get; set; } = new();

    [FormerlySerializedAs("OldLabel")]
    public string RenamedLabel { get; set; } = "";

    public double NewField { get; set; } = 42.5;
    public int TypeChangedField { get; set; } = 7;

    [Persist]
    private int _secretCounter;

    public int SecretCounter
    {
        get => _secretCounter;
        set => _secretCounter = value;
    }
}

public sealed class MarkerBehavior : Behavior
{
    public string TagNote { get; set; } = "marker";
}

/// <summary>
/// Tests for Pillar 6: Isolated PrefabStage &amp; nested prefabs, ScriptTypeReload state preservation,
/// Console source-location parsing, and SmokePerfBudget / PlayerSmokeRunner integration.
/// </summary>
[Collection("EngineStaticState")]
public sealed class EditorWorkflowAndSmokeTests : IDisposable
{
    private readonly string _tempDir;

    public EditorWorkflowAndSmokeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EditorWorkflowSmoke_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        if (PrefabStage.IsOpen)
            PrefabStage.Close(saveFirst: false);
        SceneService.Clear();
        SceneService.SetCurrentScenePath(null);
        SceneService.SetDirty(false);
        SelectionService.Clear();
        UndoService.Clear();
        Prefab.ClearCache();
    }

    public void Dispose()
    {
        if (PrefabStage.IsOpen)
            PrefabStage.Close(saveFirst: false);
        SceneService.Clear();
        SceneService.SetCurrentScenePath(null);
        SceneService.SetDirty(false);
        SelectionService.Clear();
        UndoService.Clear();
        Prefab.ClearCache();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    // ── 1. PrefabStage & Nested Prefabs ─────────────────────────────────────

    [Fact]
    public void PrefabStage_OpenEditSaveClose_RestoresParentSceneAndPropagatesToInstances()
    {
        var cratePath = Path.Combine(_tempDir, "Crate.prefab");
        var template = new GameObject("Crate");
        var lid = new GameObject("Lid");
        lid.Transform.Position = new Vector3(0, 1, 0);
        template.AddChild(lid);
        var cratePrefab = Prefab.CreateFrom(template, cratePath);
        cratePrefab.Save();

        // Populate parent scene with an unrelated object and two Crate instances.
        var parentOnly = new GameObject("ParentOnly");
        parentOnly.Transform.Position = new Vector3(7, 8, 9);
        SceneService.Add(parentOnly);

        var instA = cratePrefab.Instantiate()!;
        instA.Transform.Position = new Vector3(10, 0, 0);
        var instB = cratePrefab.Instantiate()!;
        instB.Transform.Position = new Vector3(20, 0, 0);

        var scenePath = Path.Combine(_tempDir, "Main.scene");
        SceneService.SetCurrentScenePath(scenePath);
        SelectionService.Set(parentOnly);

        int stageEvents = 0;
        Action onChanged = () => stageEvents++;
        PrefabStage.StageChanged += onChanged;
        try
        {
            Assert.True(PrefabStage.Open(cratePath));
            Assert.True(PrefabStage.IsOpen);
            Assert.Equal(Path.GetFullPath(cratePath), PrefabStage.CurrentPrefabPath);
            Assert.Equal("Crate", PrefabStage.CurrentPrefabName);
            Assert.NotNull(PrefabStage.StageRoot);
            Assert.Single(SceneService.Root);
            Assert.Same(PrefabStage.StageRoot, SceneService.Root[0]);

            // Edit child name and transform in the isolated stage.
            var stageLid = Assert.Single(PrefabStage.StageRoot!.Children);
            stageLid.Name = "ReinforcedLid";
            stageLid.Transform.Position = new Vector3(1.5, 2.5, 3.5);

            Assert.True(PrefabStage.Save());
            Assert.True(PrefabStage.Close(saveFirst: false));
            Assert.False(PrefabStage.IsOpen);
            Assert.Null(PrefabStage.StageRoot);
            Assert.Equal(scenePath, SceneService.CurrentScenePath);
            Assert.True(stageEvents >= 3);

            // Original parent scene objects restored intact.
            Assert.Equal(3, SceneService.Root.Count);
            var restoredParentOnly = SceneService.Root.Single(g => g.Name == "ParentOnly");
            Assert.Equal(7.0, restoredParentOnly.Transform.Position.X, 4);
            Assert.Equal(8.0, restoredParentOnly.Transform.Position.Y, 4);
            Assert.Equal(9.0, restoredParentOnly.Transform.Position.Z, 4);
            Assert.Same(restoredParentOnly, SelectionService.Current);

            // Both instances preserved their own root positions and received the updated child.
            var crates = SceneService.Root.Where(g => g.Name == "Crate").ToList();
            Assert.Equal(2, crates.Count);
            Assert.Contains(crates, c => Math.Abs(c.Transform.Position.X - 10.0) < 1e-4);
            Assert.Contains(crates, c => Math.Abs(c.Transform.Position.X - 20.0) < 1e-4);

            foreach (var c in crates)
            {
                var updatedChild = Assert.Single(c.Children);
                Assert.Equal("ReinforcedLid", updatedChild.Name);
                Assert.Equal(1.5, updatedChild.Transform.Position.X, 4);
                Assert.Equal(2.5, updatedChild.Transform.Position.Y, 4);
                Assert.Equal(3.5, updatedChild.Transform.Position.Z, 4);
            }
        }
        finally
        {
            PrefabStage.StageChanged -= onChanged;
        }
    }

    [Fact]
    public void PrefabStage_CloseWithoutSaving_DiscardsEditsAndKeepsParentSceneIntact()
    {
        var path = Path.Combine(_tempDir, "Lamp.prefab");
        var lamp = new GameObject("Lamp");
        lamp.AddChild(new GameObject("Bulb"));
        var prefab = Prefab.CreateFrom(lamp, path);
        prefab.Save();

        var inst = prefab.Instantiate()!;
        Assert.True(PrefabStage.Open(path));
        PrefabStage.StageRoot!.Children[0].Name = "UnsavedEdit";

        Assert.True(PrefabStage.Close(saveFirst: false));
        Assert.False(PrefabStage.IsOpen);

        var restored = Assert.Single(SceneService.Root);
        Assert.Equal("Bulb", restored.Children[0].Name);
        Assert.DoesNotContain("UnsavedEdit", Prefab.Load(path)!.SerializedData);
    }

    [Fact]
    public void PrefabStage_NestedPrefab_PreservesLinksAndPropagatesInnerUpdates()
    {
        var wheelPath = Path.Combine(_tempDir, "Wheel.prefab");
        var wheelTemplate = new GameObject("Wheel");
        var hub = new GameObject("Hub");
        hub.Transform.Position = new Vector3(0, 0, 0);
        wheelTemplate.AddChild(hub);
        var wheelPrefab = Prefab.CreateFrom(wheelTemplate, wheelPath);
        wheelPrefab.Save();

        var carPath = Path.Combine(_tempDir, "Car.prefab");
        var carTemplate = new GameObject("Car");
        carTemplate.AddChild(new GameObject("Chassis"));
        var nestedWheel = wheelPrefab.Instantiate(carTemplate)!;
        nestedWheel.Transform.Position = new Vector3(-1, 0, 2);
        var carPrefab = Prefab.CreateFrom(carTemplate, carPath);
        carPrefab.Save();

        // Place Car instance in parent scene preserving nested prefab links.
        var carInst = PrefabStage.InstantiatePreservingNested(carPrefab)!;
        carInst.Transform.Position = new Vector3(5, 0, 0);

        // 1) Open outer Car prefab, edit Chassis, save & close -> nested Wheel link must survive.
        Assert.True(PrefabStage.Open(carPath));
        var stageWheel = PrefabStage.StageRoot!.Children.Single(c => c.Name == "Wheel");
        Assert.Equal(wheelPrefab.PrefabId, stageWheel.PrefabId);
        Assert.Equal(wheelPath, stageWheel.PrefabPath);

        var stageChassis = PrefabStage.StageRoot.Children.Single(c => c.Name == "Chassis");
        stageChassis.Name = "SportChassis";

        Assert.True(PrefabStage.Close(saveFirst: true));

        var restoredCar = Assert.Single(SceneService.Root);
        Assert.Equal(5.0, restoredCar.Transform.Position.X, 4);
        Assert.Contains(restoredCar.Children, c => c.Name == "SportChassis");
        var restoredWheel = restoredCar.Children.Single(c => c.Name == "Wheel");
        Assert.Equal(wheelPrefab.PrefabId, restoredWheel.PrefabId);

        // 2) Open inner Wheel prefab, edit Hub, save & close -> nested Wheel inside Car updates automatically.
        Assert.True(PrefabStage.Open(wheelPath));
        var stageHub = Assert.Single(PrefabStage.StageRoot!.Children);
        stageHub.Name = "AlloyHub";
        stageHub.Transform.Position = new Vector3(0, 0.5, 0);
        Assert.True(PrefabStage.Close(saveFirst: true));

        var finalCar = Assert.Single(SceneService.Root);
        var finalWheel = finalCar.Children.Single(c => c.Name == "Wheel");
        var finalHub = Assert.Single(finalWheel.Children);
        Assert.Equal("AlloyHub", finalHub.Name);
        Assert.Equal(0.5, finalHub.Transform.Position.Y, 4);
    }

    // ── 2. ScriptTypeReload State Capture & Restore ─────────────────────────

    [Fact]
    public void ScriptTypeReload_CaptureAndRestoreBehaviorStates_PreservesValuesAcrossScene()
    {
        var hero = new GameObject("Hero");
        var s1 = hero.AddBehavior<HotReloadScriptV1>();
        s1.Health = 250;
        s1.Speed = 12.5f;
        s1.IsBoss = true;
        s1.Title = "Paladin";
        s1.SpawnOffset = new Vector3(1.25, 2.5, -3.75);
        s1.Velocity = new SN.Vector3(4f, 5f, 6f);
        s1.Mode = HotReloadModeV1.Attack;
        s1.Tags = new List<string> { "melee", "leader" };
        s1.SecretCounter = 77;
        SceneService.Add(hero);

        var captured = ScriptTypeReload.CaptureBehaviorStates(SceneService.Root);
        Assert.NotEmpty(captured);

        // Reset instance values to defaults (simulating freshly constructed post-reload behavior).
        s1.Health = 0;
        s1.Speed = 0f;
        s1.IsBoss = false;
        s1.Title = "";
        s1.SpawnOffset = new Vector3(0, 0, 0);
        s1.Velocity = SN.Vector3.Zero;
        s1.Mode = HotReloadModeV1.Idle;
        s1.Tags = new List<string>();
        s1.SecretCounter = 0;

        int restored = ScriptTypeReload.RestoreBehaviorStates(SceneService.Root, captured);
        Assert.Equal(1, restored);
        Assert.Equal(250, s1.Health);
        Assert.Equal(12.5f, s1.Speed);
        Assert.True(s1.IsBoss);
        Assert.Equal("Paladin", s1.Title);
        Assert.Equal(1.25, s1.SpawnOffset.X, 4);
        Assert.Equal(2.5, s1.SpawnOffset.Y, 4);
        Assert.Equal(-3.75, s1.SpawnOffset.Z, 4);
        Assert.Equal(new SN.Vector3(4f, 5f, 6f), s1.Velocity);
        Assert.Equal(HotReloadModeV1.Attack, s1.Mode);
        Assert.Equal(new[] { "melee", "leader" }, s1.Tags);
        Assert.Equal(77, s1.SecretCounter);
    }

    [Fact]
    public void ScriptTypeReload_TryMigrateToType_PreservesStateAndHandlesAddedRemovedRenamedFields()
    {
        var go = new GameObject("Boss");
        var v1 = go.AddBehavior<HotReloadScriptV1>();
        var marker = go.AddBehavior<MarkerBehavior>();
        v1.Health = 900;
        v1.Speed = 8.25f;
        v1.IsBoss = true;
        v1.Title = "Dragon";
        v1.SpawnOffset = new Vector3(10, 20, 30);
        v1.Velocity = new SN.Vector3(1f, 2f, 3f);
        v1.Mode = HotReloadModeV1.Patrol;
        v1.Tags = new List<string> { "fire", "flying" };
        v1.RemovedField = 12345;
        v1.OldLabel = "AncientWyrm";
        v1.TypeChangedField = "incompatible-string";
        v1.SecretCounter = 314;

        Behavior b = v1;
        bool migrated = ScriptTypeReload.TryMigrateToType(go, ref b, typeof(HotReloadScriptV2));

        Assert.True(migrated);
        var v2 = Assert.IsType<HotReloadScriptV2>(b);

        // Component order preserved (v2 remains before MarkerBehavior).
        Assert.Same(v2, go.Behaviors[0]);
        Assert.Same(marker, go.Behaviors[1]);

        Assert.Equal(900, v2.Health);
        Assert.Equal(8.25f, v2.Speed);
        Assert.True(v2.IsBoss);
        Assert.Equal("Dragon", v2.Title);
        Assert.Equal(10.0, v2.SpawnOffset.X, 4);
        Assert.Equal(20.0, v2.SpawnOffset.Y, 4);
        Assert.Equal(30.0, v2.SpawnOffset.Z, 4);
        Assert.Equal(new SN.Vector3(1f, 2f, 3f), v2.Velocity);
        Assert.Equal(HotReloadModeV2.Patrol, v2.Mode);
        Assert.Equal(new[] { "fire", "flying" }, v2.Tags);
        Assert.Equal("AncientWyrm", v2.RenamedLabel);
        Assert.Equal(314, v2.SecretCounter);

        // Newly added field keeps its default; incompatible type change didn't throw and kept default.
        Assert.Equal(42.5, v2.NewField, 4);
        Assert.Equal(7, v2.TypeChangedField);
    }

    // ── 3. Console Source Location Parsing ──────────────────────────────────

    [Theory]
    [InlineData("File.cs(12,5)", "File.cs", 12, 5)]
    [InlineData("Assets/Scripts/Player.cs(42,15): error CS1002: ; expected", "Assets/Scripts/Player.cs", 42, 15)]
    [InlineData(@"[Build] C:\My Project\Assets\Scripts\Enemy.cs(100,3): warning CS0168", @"C:\My Project\Assets\Scripts\Enemy.cs", 100, 3)]
    [InlineData("Shaders/Water.shader(19,8): syntax error", "Shaders/Water.shader", 19, 8)]
    [InlineData(@"   at Game.Player.Update() in C:\proj\A.cs:line 99", @"C:\proj\A.cs", 99, 1)]
    [InlineData(@"in C:\proj\A.cs:line 99", @"C:\proj\A.cs", 99, 1)]
    [InlineData("NullReferenceException in Update at Game.Foo() in Assets/Scripts/Bar.cs:line 27", "Assets/Scripts/Bar.cs", 27, 1)]
    [InlineData("MyScript.cs:18", "MyScript.cs", 18, 1)]
    [InlineData("Assets/Scripts/MyScript.cs:18:7", "Assets/Scripts/MyScript.cs", 18, 7)]
    [InlineData("Error compiling Water.shader:55", "Water.shader", 55, 1)]
    public void ConsolePanel_TryParseSourceLocation_ParsesAllSupportedFormats(
        string message, string expectedPath, int expectedLine, int expectedColumn)
    {
        bool ok = ConsolePanel.TryParseSourceLocation(message, out var path, out var line, out var col);
        Assert.True(ok);
        Assert.Equal(expectedPath, path);
        Assert.Equal(expectedLine, line);
        Assert.Equal(expectedColumn, col);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Plain info message without file paths")]
    [InlineData("Timestamp 12:34:56 completed")]
    [InlineData("No line number in Player.cs")]
    public void ConsolePanel_TryParseSourceLocation_RejectsNonSourceMessages(string message)
    {
        Assert.False(ConsolePanel.TryParseSourceLocation(message, out var path, out var line, out var col));
        Assert.Equal(string.Empty, path);
        Assert.Equal(0, line);
        Assert.Equal(0, col);
    }

    [Fact]
    public void ConsolePanel_ResolveSourcePath_ResolvesProjectRelativeAndBareFilenames()
    {
        var scriptsDir = Path.Combine(_tempDir, "Assets", "Scripts", "Gameplay");
        Directory.CreateDirectory(scriptsDir);
        var scriptAbs = Path.Combine(scriptsDir, "HeroController.cs");
        File.WriteAllText(scriptAbs, "// hero");

        Assert.Equal(
            Path.GetFullPath(scriptAbs),
            ConsolePanel.ResolveSourcePath("Assets/Scripts/Gameplay/HeroController.cs", _tempDir));
        Assert.Equal(
            Path.GetFullPath(scriptAbs),
            ConsolePanel.ResolveSourcePath("HeroController.cs", _tempDir));
    }

    // ── 4. SmokePerfBudget & PlayerSmokeRunner ──────────────────────────────

    [Fact]
    public void SmokePerfBudget_Evaluate_PassesWithinLimitsAndReportsExactViolations()
    {
        var samples = new double[20];
        for (int i = 0; i < 18; i++) samples[i] = 8.0;
        samples[18] = 14.0;
        samples[19] = 16.0; // p95 (19th of 20) = 14.0, max = 16.0, avg = 8.7

        var report = SmokePerfReport.FromSamples(
            samples,
            totalAllocatedBytes: 20 * 1024,
            errorCount: 0,
            partAvgMs: new Dictionary<string, double> { ["scripts"] = 3.2 },
            scene: "Test.scene");

        Assert.Equal(20, report.FramesMeasured);
        Assert.Equal(8.7, report.AvgFrameMs, 3);
        Assert.Equal(14.0, report.P95FrameMs, 3);
        Assert.Equal(16.0, report.MaxFrameMs, 3);
        Assert.Equal(1024.0, report.BytesPerFrame, 3);

        // Passing budget
        var passingBudget = new SmokePerfBudget
        {
            MaxAvgFrameMs = 16.6,
            MaxP95FrameMs = 20.0,
            MaxBytesPerFrame = 4096,
            AllowErrors = false
        };
        var passRes = passingBudget.Evaluate(report);
        Assert.True(passRes.Passed);
        Assert.Empty(passRes.Violations);

        // Failing budget across all 4 checks
        report.ErrorCount = 2;
        var strictBudget = new SmokePerfBudget
        {
            MaxAvgFrameMs = 5.0,
            MaxP95FrameMs = 10.0,
            MaxBytesPerFrame = 512,
            AllowErrors = false
        };
        var failRes = strictBudget.Evaluate(report);
        Assert.False(failRes.Passed);
        Assert.Equal(4, failRes.Violations.Count);
        Assert.Contains(failRes.Violations, v => v.Contains("AvgFrameMs", StringComparison.Ordinal));
        Assert.Contains(failRes.Violations, v => v.Contains("P95FrameMs", StringComparison.Ordinal));
        Assert.Contains(failRes.Violations, v => v.Contains("BytesPerFrame", StringComparison.Ordinal));
        Assert.Contains(failRes.Violations, v => v.Contains("ErrorCount", StringComparison.Ordinal));

        // AllowErrors = true suppresses only the ErrorCount violation
        strictBudget.AllowErrors = true;
        var allowErrRes = strictBudget.Evaluate(report);
        Assert.False(allowErrRes.Passed);
        Assert.Equal(3, allowErrRes.Violations.Count);
        Assert.DoesNotContain(allowErrRes.Violations, v => v.Contains("ErrorCount", StringComparison.Ordinal));
    }

    [Fact]
    public void SmokePerfBudget_ParseFrameProfilePartAvgMs_ExtractsParts()
    {
        var lines = new[]
        {
            "by part, ms per frame: scripts 1.2, scene upkeep 0.3, shadows 4.5",
            "slowest frame 12 ms: shadows 8.0"
        };
        var parts = SmokePerfBudget.ParseFrameProfilePartAvgMs(lines);
        Assert.Equal(1.2, parts["scripts"], 3);
        Assert.Equal(0.3, parts["scene upkeep"], 3);
        Assert.Equal(4.5, parts["shadows"], 3);
    }

    [Fact]
    public void PlayerSmokeRunner_ParsesReportAndBudgetFlagsAndEnforcesBudget()
    {
        var dataDir = Path.Combine(_tempDir, "Data");
        var scenesDir = Path.Combine(dataDir, "Scenes");
        Directory.CreateDirectory(scenesDir);

        var scenePath = Path.Combine(scenesDir, "Empty.scene");
        SceneSerialization.SaveScene(scenePath, new[] { new GameObject("RootObj") });

        var buildJson = Path.Combine(dataDir, "build.json");
        File.WriteAllText(buildJson, """{"startupScene":"Empty.scene","scenes":["Empty.scene"]}""");

        var reportPath = Path.Combine(_tempDir, "reports", "smoke_report.json");
        var budgetPassPath = Path.Combine(_tempDir, "budget_pass.json");
        var budgetFailPath = Path.Combine(_tempDir, "budget_fail.json");

        File.WriteAllText(budgetPassPath, new SmokePerfBudget
        {
            MaxAvgFrameMs = 10_000,
            MaxP95FrameMs = 10_000,
            MaxBytesPerFrame = 100_000_000,
            AllowErrors = false
        }.ToJson());

        File.WriteAllText(budgetFailPath, new SmokePerfBudget
        {
            MaxAvgFrameMs = -0.001,
            AllowErrors = false
        }.ToJson());

        var parsed = PlayerSmokeRunner.TryParseArgs(new[]
        {
            "--smoke", "5",
            "--smoke-report", reportPath,
            "--smoke-budget", budgetPassPath,
            buildJson
        });
        Assert.NotNull(parsed);
        Assert.Equal(5, parsed!.Frames);
        Assert.Equal(reportPath, parsed.SmokeReportPath);
        Assert.Equal(budgetPassPath, parsed.SmokeBudgetPath);
        Assert.Equal(Path.GetFullPath(buildJson), parsed.BuildJsonPath);

        // Passing smoke run writes report JSON and returns exit code 0.
        var passOutput = new StringWriter();
        parsed.Output = passOutput;
        var passResult = PlayerSmokeRunner.Run(parsed);
        Assert.Equal(0, passResult.ExitCode);
        Assert.Equal(5, passResult.FramesRun);
        Assert.NotNull(passResult.PerfReport);
        Assert.Equal(5, passResult.PerfReport!.FramesMeasured);
        Assert.True(File.Exists(reportPath));
        var diskReport = SmokePerfReport.FromJson(File.ReadAllText(reportPath));
        Assert.NotNull(diskReport);
        Assert.Equal(5, diskReport!.FramesMeasured);
        Assert.Contains("[SmokePerf]", passOutput.ToString());

        // Violated budget returns non-zero exit code.
        var failOutput = new StringWriter();
        var failResult = PlayerSmokeRunner.Run(new PlayerSmokeRunner.Options
        {
            BuildJsonPath = buildJson,
            Frames = 3,
            SmokeBudgetPath = budgetFailPath,
            Output = failOutput
        });
        Assert.Equal(1, failResult.ExitCode);
        Assert.NotNull(failResult.BudgetResult);
        Assert.False(failResult.BudgetResult!.Passed);
        Assert.Contains("Performance budget violated", failResult.Failure);
    }
}
