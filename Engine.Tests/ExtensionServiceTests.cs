using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Game_Engine.Core;
using Game_Engine.Core.Extensibility;
using Xunit;

namespace Engine.Tests;

public sealed class TestMenuExtension : EditorExtension
{
    public static int DisposeCount;

    public override void Contribute(EditorUI ui)
    {
        ui.Menu("Test Tools")
            .Command("Do Thing", "tests.ext.do-thing")
            .Separator()
            .Submenu("More")
                .Command("Nested", "tests.ext.nested")
            .EndSubmenu();
    }

    public override void Dispose() => DisposeCount++;
}

public sealed class TestThrowingContributeExtension : EditorExtension
{
    public override void Contribute(EditorUI ui) => throw new InvalidOperationException("boom from Contribute");
}

public sealed class TestThrowingCtorExtension : EditorExtension
{
    public TestThrowingCtorExtension() => throw new InvalidOperationException("boom from ctor");
    public override void Contribute(EditorUI ui) { }
}

/// <summary>Menu model + diagnostics only; Avalonia menu items are never built.</summary>
[Collection("EngineStaticState")]
public sealed class ExtensionServiceTests : IDisposable
{
    private readonly string _tempDir;

    public ExtensionServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EngineExt_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        ExtensionService.Clear();
    }

    public void Dispose()
    {
        ExtensionService.Clear();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static List<MenuNode> MenuRoots()
    {
        var f = typeof(ExtensionService).GetField("_menuRoots", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(f);
        return (List<MenuNode>)f!.GetValue(null)!;
    }

    [Fact]
    public void RefreshFromAssemblies_BuildsMenuModelAndRecordsDiagnostics()
    {
        int changed = 0;
        Action onChanged = () => changed++;
        ExtensionService.Changed += onChanged;
        try
        {
            ExtensionService.RefreshFromAssemblies(new[] { typeof(TestMenuExtension).Assembly });
        }
        finally
        {
            ExtensionService.Changed -= onChanged;
        }

        Assert.Equal(1, changed);

        var snap = ExtensionDiagnostics.Last;
        Assert.NotNull(snap);
        Assert.Equal("Assemblies", snap!.LoadSource);
        Assert.Contains(typeof(TestMenuExtension).FullName, snap.ExtensionTypeNames);
        Assert.Contains(typeof(TestThrowingContributeExtension).FullName, snap.ExtensionTypeNames);
        Assert.DoesNotContain(typeof(TestThrowingCtorExtension).FullName, snap.ExtensionTypeNames);
        Assert.Contains(snap.Errors, e => e.Contains("CreateInstance failed") && e.Contains(nameof(TestThrowingCtorExtension)));
        Assert.Contains(snap.Errors, e => e.Contains("Contribute failed") && e.Contains(nameof(TestThrowingContributeExtension)));

        var menu = Assert.Single(MenuRoots(), m => m.Header == "Test Tools");
        Assert.Equal(MenuNodeKind.Menu, menu.Kind);
        Assert.Equal(3, menu.Children.Count);
        Assert.Equal(MenuNodeKind.Item, menu.Children[0].Kind);
        Assert.Equal(MenuItemActionKind.Command, menu.Children[0].ActionKind);
        Assert.Equal("tests.ext.do-thing", menu.Children[0].CommandId);
        Assert.Equal(MenuNodeKind.Separator, menu.Children[1].Kind);
        var sub = menu.Children[2];
        Assert.Equal(MenuNodeKind.Menu, sub.Kind);
        Assert.Equal("More", sub.Header);
        Assert.Equal("tests.ext.nested", Assert.Single(sub.Children).CommandId);

        var issues = ExtensionDiagnostics.GetValidationIssues();
        Assert.Contains(issues, i => i.StartsWith("Extensions [Assemblies]"));
        Assert.Contains(issues, i => i.Contains("Error: CreateInstance failed"));
    }

    [Fact]
    public void Clear_DisposesInstancesAndEmptiesMenus()
    {
        ExtensionService.RefreshFromAssemblies(new[] { typeof(TestMenuExtension).Assembly });
        Assert.NotEmpty(MenuRoots());

        int before = TestMenuExtension.DisposeCount;
        ExtensionService.Clear();
        Assert.Equal(before + 1, TestMenuExtension.DisposeCount);
        Assert.Empty(MenuRoots());
    }

    [Fact]
    public void RefreshFromAssemblies_EmptyList_ProducesNoExtensions()
    {
        ExtensionService.RefreshFromAssemblies(Array.Empty<Assembly>());
        Assert.Empty(MenuRoots());
        Assert.NotNull(ExtensionDiagnostics.Last);
        Assert.Empty(ExtensionDiagnostics.Last!.ExtensionTypeNames);
        Assert.Empty(ExtensionDiagnostics.Last.Errors);
    }

    [Fact]
    public void MenuBuilder_ItemBeforeMenu_Throws()
    {
        var builder = (MenuBuilder)Activator.CreateInstance(typeof(MenuBuilder), nonPublic: true)!;
        Assert.Throws<InvalidOperationException>(() => builder.Command("x", "y"));
        Assert.Throws<ArgumentException>(() => builder.Menu(" "));
    }

    [Fact]
    public void Manifest_TryLoad_RejectsUnsupportedSchemaAndBadJson()
    {
        var path = Path.Combine(_tempDir, EditorExtensionsManifest.FileName);

        Assert.Null(EditorExtensionsManifest.TryLoad(path, out var err));
        Assert.Null(err);

        File.WriteAllText(path, "{ \"schemaVersion\": 2 }");
        Assert.Null(EditorExtensionsManifest.TryLoad(path, out err));
        Assert.Contains("schemaVersion 2", err);

        File.WriteAllText(path, "{ not json");
        Assert.Null(EditorExtensionsManifest.TryLoad(path, out err));
        Assert.False(string.IsNullOrEmpty(err));

        File.WriteAllText(path, "{ // comment\n \"displayName\": \"Pack\", \"assemblies\": [\"EditorScripts_1.dll\"], }");
        var m = EditorExtensionsManifest.TryLoad(path, out err);
        Assert.Null(err);
        Assert.NotNull(m);
        Assert.Equal("Pack", m!.DisplayName);
        Assert.Equal(new[] { "EditorScripts_1.dll" }, m.Assemblies);
    }

    [Fact]
    public void Manifest_ResolveDllPaths_SortsDefaultSetAndHonoursExplicitList()
    {
        File.WriteAllText(Path.Combine(_tempDir, "EditorScripts_b.dll"), "b");
        File.WriteAllText(Path.Combine(_tempDir, "EditorScripts_A.dll"), "a");
        File.WriteAllText(Path.Combine(_tempDir, "Other.dll"), "o");

        var all = EditorExtensionsManifest.ResolveDllPaths(_tempDir, null, "1.0.0", out var skip);
        Assert.Null(skip);
        Assert.Equal(new[] { "EditorScripts_A.dll", "EditorScripts_b.dll" }, all!.Select(Path.GetFileName));

        var explicitList = EditorExtensionsManifest.ResolveDllPaths(_tempDir,
            new EditorExtensionsManifest { Assemblies = new List<string> { "Other.dll", "Missing.dll", @"..\EditorScripts_b.dll" } },
            "1.0.0", out skip);
        Assert.Null(skip);
        Assert.Equal(new[] { "Other.dll", "EditorScripts_b.dll" }, explicitList!.Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("2.0.0", null, "below manifest MinEngineVersion")]
    [InlineData(null, "0.5", "above manifest MaxEngineVersion")]
    [InlineData("x.y", null, "Invalid MinEngineVersion")]
    [InlineData(null, "bad", "Invalid MaxEngineVersion")]
    public void Manifest_ResolveDllPaths_RejectsEngineVersionOutOfRange(string? min, string? max, string expected)
    {
        var m = new EditorExtensionsManifest { MinEngineVersion = min, MaxEngineVersion = max };
        Assert.Null(EditorExtensionsManifest.ResolveDllPaths(_tempDir, m, "1.0.0", out var skip));
        Assert.Contains(expected, skip);
    }

    [Fact]
    public void Manifest_ResolveDllPaths_EnforcesDependsOnFilesAndTrustedHashes()
    {
        var dll = Path.Combine(_tempDir, "EditorScripts_1.dll");
        File.WriteAllText(dll, "payload");

        Assert.Null(EditorExtensionsManifest.ResolveDllPaths(Path.Combine(_tempDir, "nope"), null, "1.0.0", out var skip));
        Assert.Equal("EditorScripts folder missing", skip);

        var deps = new EditorExtensionsManifest { DependsOnFiles = new List<string> { "data.bin" } };
        Assert.Null(EditorExtensionsManifest.ResolveDllPaths(_tempDir, deps, "1.0.0", out skip));
        Assert.Contains("data.bin", skip);

        var wrongHash = new EditorExtensionsManifest
        {
            TrustedAssemblies = new List<TrustedAssemblyFingerprint> { new() { File = "EditorScripts_1.dll", Sha256 = new string('0', 64) } }
        };
        Assert.Null(EditorExtensionsManifest.ResolveDllPaths(_tempDir, wrongHash, "1.0.0", out skip));
        Assert.Contains("SHA-256 mismatch", skip);

        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))).ToLowerInvariant();
        var goodHash = new EditorExtensionsManifest
        {
            TrustedAssemblies = new List<TrustedAssemblyFingerprint> { new() { File = "EditorScripts_1.dll", Sha256 = hash } }
        };
        var ok = EditorExtensionsManifest.ResolveDllPaths(_tempDir, goodHash, "1.0.0", out skip);
        Assert.Null(skip);
        Assert.Equal(dll, Assert.Single(ok!));
    }

    [Theory]
    [InlineData("1", 1, 0, 0)]
    [InlineData("1.2", 1, 2, 0)]
    [InlineData(" 0.0.7 ", 0, 0, 7)]
    public void Manifest_TryParseVersionTriplet_ParsesPartialVersions(string s, int major, int minor, int build)
    {
        Assert.True(EditorExtensionsManifest.TryParseVersionTriplet(s, out var v));
        Assert.Equal(new Version(major, minor, build), v);
    }
}
