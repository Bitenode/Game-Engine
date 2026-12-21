using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Game_Engine.Core;
using Game_Engine.Core.Assets;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Data;
using Game_Engine.Views.Inspector;
using Xunit;
using CoreVector3 = Game_Engine.Core.Vector3;

namespace Engine.Tests;

public sealed class AssetPathHolderBehavior : Behavior
{
    [Persist] public string TexturePath { get; set; } = "";
    [Persist] public string OtherPath { get; set; } = "";
    public List<string> Extra { get; set; } = new();
}

public sealed class MultiEditTestComponent : Behavior
{
    [Persist] public float Speed { get; set; }
    [Persist] public string Label { get; set; } = "";
    [Persist] public bool Flag { get; set; }
    [Persist] public List<string> Items { get; set; } = new();
}

public enum TestItemKind { Common, Rare }

public sealed class TestItemData : DataAsset
{
    public string Title { get; set; } = "";
    public int Count { get; set; }
    public float Weight { get; set; }
    public TestItemKind Kind { get; set; }
    public List<string> Tags { get; set; } = new();
    public CoreVector3 Offset { get; set; } = new CoreVector3();
}

public sealed class DataAssetHolderBehavior : Behavior
{
    [Persist] public TestItemData? Item { get; set; }
    [Persist, AssetPath(".asset")] public string ItemPath { get; set; } = "";
}

[Collection("EngineStaticState")]
public sealed class AssetsAndInspectorTests : IDisposable
{
    readonly string _root;

    public AssetsAndInspectorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "AssetsInspector_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_root, "Assets"));
        Directory.CreateDirectory(Path.Combine(_root, "Scenes"));
        SceneService.Clear();
        UndoService.Clear();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "AssetsInspectorTest",
            RootPath = _root
        });
        Localization.PreferencesPath = Path.Combine(_root, "Saves", "Prefs", "localization.json");
        Localization.UnregisterAllTables();
        Localization.Reload();
        DataAsset.ClearCache();
        AssetDatabase.Reset();
    }

    public void Dispose()
    {
        SceneService.Clear();
        UndoService.Clear();
        Localization.PreferencesPath = null;
        Localization.UnregisterAllTables();
        DataAsset.ClearCache();
        AssetDatabase.Reset();
        ProjectService.Close();
        Localization.Reload();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    string Abs(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));

    string Write(string rel, string text)
    {
        var p = Abs(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    static string J(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true });

    // ------------------------------------------------------------------ item 13: rename-safe references

    [Fact]
    public void RenameAsset_RewritesSceneFile_PrefabFile_InMemoryObject_AndSidecars()
    {
        var hero = Write("Assets/Textures/Hero.png", "png-bytes");
        Write("Assets/Textures/Hero.png.import.json", "{\"filter\":\"point\"}");
        Write("Assets/Textures/Hero2.png", "other");
        var heroAbsJsonForm = hero; // JSON-escaped when serialized below

        var scene = Write("Scenes/Level.scene", J(new
        {
            objects = new object[]
            {
                new { texture = "Assets/Textures/Hero.png", other = "Assets/Textures/Hero2.png" },
                new { texture = heroAbsJsonForm },
                new { texture = "Textures/Hero.png" },
                new { texture = "Assets/Textures/Hero.png.bak" },
            }
        }));
        var prefab = Write("Assets/Prefabs/Enemy.prefab", J(new { sprite = "Assets\\Textures\\Hero.png", keep = "Assets/Textures/Hero2.png" }));

        var go = new GameObject("Holder");
        var holder = new AssetPathHolderBehavior
        {
            TexturePath = "Assets/Textures/Hero.png",
            OtherPath = "Assets/Textures/Hero2.png",
            Extra = new List<string> { "Assets/Textures/Hero.png" }
        };
        go.AddBehavior(holder);
        SceneService.Add(go);

        var dst = Abs("Assets/Textures/Player.png");
        var result = AssetReferenceRewriter.MoveAsset(hero, dst, new[] { go });

        Assert.False(File.Exists(hero));
        Assert.True(File.Exists(dst));
        Assert.True(File.Exists(dst + ".import.json"));
        Assert.False(File.Exists(hero + ".import.json"));

        var sceneText = File.ReadAllText(scene);
        using (var doc = JsonDocument.Parse(sceneText))
        {
            var objs = doc.RootElement.GetProperty("objects");
            Assert.Equal("Assets/Textures/Player.png", objs[0].GetProperty("texture").GetString());
            Assert.Equal("Assets/Textures/Hero2.png", objs[0].GetProperty("other").GetString());
            Assert.Equal(dst, objs[1].GetProperty("texture").GetString());
            Assert.Equal("Textures/Player.png", objs[2].GetProperty("texture").GetString());
            Assert.Equal("Assets/Textures/Hero.png.bak", objs[3].GetProperty("texture").GetString());
        }

        using (var doc = JsonDocument.Parse(File.ReadAllText(prefab)))
        {
            Assert.Equal("Assets\\Textures\\Player.png", doc.RootElement.GetProperty("sprite").GetString());
            Assert.Equal("Assets/Textures/Hero2.png", doc.RootElement.GetProperty("keep").GetString());
        }

        Assert.Equal("Assets/Textures/Player.png", holder.TexturePath);
        Assert.Equal("Assets/Textures/Hero2.png", holder.OtherPath);
        Assert.Equal("Assets/Textures/Player.png", holder.Extra[0]);
        Assert.True(result.FileReferences >= 4);
        Assert.True(result.ObjectReferences >= 2);
        Assert.Contains(result.ChangedFiles, f => f.EndsWith("Level.scene", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.ChangedFiles, f => f.EndsWith("Enemy.prefab", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RenameFolder_RewritesPathPrefix_WithoutFalsePositives()
    {
        Write("Assets/Textures/A.png", "a");
        Write("Assets/Textures/Sub/B.png", "b");
        Write("Assets/Textures2/A2.png", "c");
        Write("Assets/Textures.meta", "{}");
        var scene = Write("Scenes/Main.scene", J(new
        {
            a = "Assets/Textures/A.png",
            b = "Assets/Textures/Sub/B.png",
            folder = "Assets/Textures",
            sibling = "Assets/Textures2/A2.png",
            lookalike = "Assets/TexturesOld/A.png"
        }));

        AssetReferenceRewriter.MoveAsset(Abs("Assets/Textures"), Abs("Assets/Art/Textures"), Array.Empty<GameObject>());

        Assert.True(File.Exists(Abs("Assets/Art/Textures/Sub/B.png")));
        Assert.True(File.Exists(Abs("Assets/Art/Textures.meta")));
        using var doc = JsonDocument.Parse(File.ReadAllText(scene));
        var r = doc.RootElement;
        Assert.Equal("Assets/Art/Textures/A.png", r.GetProperty("a").GetString());
        Assert.Equal("Assets/Art/Textures/Sub/B.png", r.GetProperty("b").GetString());
        Assert.Equal("Assets/Art/Textures", r.GetProperty("folder").GetString());
        Assert.Equal("Assets/Textures2/A2.png", r.GetProperty("sibling").GetString());
        Assert.Equal("Assets/TexturesOld/A.png", r.GetProperty("lookalike").GetString());
    }

    [Fact]
    public void RewriteJsonText_DoesNotTouchLongerNames()
    {
        var forms = AssetReferenceRewriter.BuildForms(Abs("Assets/Textures/A.png"), Abs("Assets/Textures/B.png"), _root);
        var text = "{\"x\":\"Assets/Textures/A2.png\",\"y\":\"Assets/Textures/A.png\",\"z\":\"My Assets/Textures/A.png\"}";
        var outText = AssetReferenceRewriter.RewriteJsonText(text, forms, out int n);
        Assert.Equal(1, n);
        Assert.Contains("\"Assets/Textures/A2.png\"", outText);
        Assert.Contains("\"Assets/Textures/B.png\"", outText);
        Assert.Contains("\"My Assets/Textures/A.png\"", outText);
    }

    [Fact]
    public void MoveAssetUndoable_UndoMovesBackAndRestoresReferences()
    {
        var mat = Write("Assets/Materials/Rock.material", "{\"name\":\"Rock\"}");
        var scene = Write("Scenes/S.scene", J(new { material = "Assets/Materials/Rock.material" }));

        var dst = Abs("Assets/Materials/Stone.material");
        int before = UndoService.UndoCount;
        AssetReferenceRewriter.MoveAssetUndoable(mat, dst, "Rename");
        Assert.Equal(before + 1, UndoService.UndoCount);
        Assert.True(File.Exists(dst));
        Assert.Contains("Assets/Materials/Stone.material", File.ReadAllText(scene));

        UndoService.Undo();
        Assert.True(File.Exists(mat));
        Assert.False(File.Exists(dst));
        Assert.Contains("Assets/Materials/Rock.material", File.ReadAllText(scene));

        UndoService.Redo();
        Assert.True(File.Exists(dst));
        Assert.Contains("Assets/Materials/Stone.material", File.ReadAllText(scene));
    }

    [Fact]
    public void AssetDatabase_DetectsExternalMove_AndRewritesReferences()
    {
        var src = Write("Assets/Audio/Jump.wav", "RIFF-wave-data-123");
        var scene = Write("Scenes/S.scene", J(new { clip = "Assets/Audio/Jump.wav" }));
        AssetDatabase.Reset();
        AssetDatabase.Refresh(_root, rewriteReferences: false);
        var guid = AssetDatabase.GetGuid(src);
        Assert.False(string.IsNullOrEmpty(guid));

        // moved outside the editor
        var dst = Abs("Assets/Sfx/Jump.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Move(src, dst);

        var r = AssetDatabase.Refresh(_root, rewriteReferences: true, Array.Empty<GameObject>());
        Assert.Single(r.Moves);
        Assert.Equal(guid, AssetDatabase.GetGuid(dst));
        Assert.Contains("Assets/Sfx/Jump.wav", File.ReadAllText(scene));
    }

    [Fact]
    public void AssetPathRemap_PrefersLongestMatchingFolderSuffix()
    {
        var a = Write("Assets/Props/hero.png", "1");
        var b = Write("Assets/New/Characters/Hero/hero.png", "2");
        var c = Write("Assets/X/Hero/hero.png", "3");
        AssetPathRemap.InvalidateIndex();

        var chosen = AssetPathRemap.ChooseBestCandidate("C:/Elsewhere/Old/Characters/Hero/hero.png", new[] { a, b, c }, warn: false);
        Assert.Equal(b, chosen);

        var viaRemap = AssetPathRemap.FindUnderAssets("D:/Other/Checkout/Stuff/Characters/Hero/hero.png", Abs("Assets"));
        Assert.Equal(Path.GetFullPath(b), Path.GetFullPath(viaRemap!));

        // No folder overlap: the shortest path wins deterministically.
        var fallback = AssetPathRemap.ChooseBestCandidate("Q:/zzz/hero.png", new[] { b, a }, warn: false);
        Assert.Equal(a, fallback);
    }

    // ------------------------------------------------------------------ item 15: data assets

    [Fact]
    public void DataAsset_SaveLoad_RoundTripsAndCaches()
    {
        var asset = new TestItemData
        {
            Title = "Potion",
            Count = 3,
            Weight = 0.5f,
            Kind = TestItemKind.Rare,
            Tags = new List<string> { "heal", "consumable" },
            Offset = new CoreVector3(1, 2, 3)
        };
        DataAsset.Save(asset, Abs("Assets/Data/Potion.asset"));
        Assert.Equal("Assets/Data/Potion.asset", asset.AssetPath);

        var json = File.ReadAllText(Abs("Assets/Data/Potion.asset"));
        Assert.Contains("\"$type\"", json);
        Assert.Contains(typeof(TestItemData).FullName!, json);

        DataAsset.ClearCache();
        var loaded = DataAsset.Load<TestItemData>("Assets/Data/Potion.asset");
        Assert.NotNull(loaded);
        Assert.Equal("Potion", loaded!.Title);
        Assert.Equal(3, loaded.Count);
        Assert.Equal(0.5f, loaded.Weight);
        Assert.Equal(TestItemKind.Rare, loaded.Kind);
        Assert.Equal(new[] { "heal", "consumable" }, loaded.Tags);
        Assert.Equal(2, loaded.Offset.Y);

        Assert.Same(loaded, DataAsset.Load<TestItemData>("Assets/Data/Potion.asset"));
        Assert.Same(loaded, DataAsset.Load<TestItemData>("Data/Potion.asset"));
        Assert.Same(loaded, DataAsset.Load(Abs("Assets/Data/Potion.asset")));

        // Changed on disk → re-read into the same instance
        var edited = json.Replace("\"Potion\"", "\"Elixir\"");
        File.WriteAllText(Abs("Assets/Data/Potion.asset"), edited);
        File.SetLastWriteTimeUtc(Abs("Assets/Data/Potion.asset"), DateTime.UtcNow.AddSeconds(5));
        var reloaded = DataAsset.Load<TestItemData>("Assets/Data/Potion.asset");
        Assert.Same(loaded, reloaded);
        Assert.Equal("Elixir", reloaded!.Title);
    }

    [Fact]
    public void DataAsset_CreateAsset_FindTypes_AndComponentFieldPersistsAsPath()
    {
        Assert.Contains(typeof(TestItemData), DataAsset.FindDataAssetTypes());

        var created = (TestItemData)DataAsset.CreateAsset(typeof(TestItemData), Abs("Assets/Data/Sword.asset"));
        created.Title = "Sword";
        DataAsset.Save(created);
        Assert.Equal(typeof(TestItemData).FullName, DataAsset.PeekTypeName(Abs("Assets/Data/Sword.asset")));

        var go = new GameObject("Holder");
        go.AddBehavior(new DataAssetHolderBehavior { Item = created, ItemPath = "Assets/Data/Sword.asset" });
        var json = SceneSerialization.SerializeGameObjectToJson(go);
        Assert.Contains("Assets/Data/Sword.asset", json);

        DataAsset.ClearCache();
        var copy = SceneSerialization.DeserializeGameObjectFromJson(json);
        var holder = copy!.Behaviors.OfType<DataAssetHolderBehavior>().Single();
        Assert.NotNull(holder.Item);
        Assert.Equal("Sword", holder.Item!.Title);
        Assert.Same(holder.Item, DataAsset.Load<TestItemData>(holder.ItemPath));
    }

    [Fact]
    public void DataAsset_MoveKeepsCachedInstanceAndPath()
    {
        var a = (TestItemData)DataAsset.CreateAsset(typeof(TestItemData), Abs("Assets/Data/Shield.asset"));
        AssetReferenceRewriter.MoveAsset(Abs("Assets/Data/Shield.asset"), Abs("Assets/Items/Shield.asset"), Array.Empty<GameObject>());
        Assert.Equal("Assets/Items/Shield.asset", a.AssetPath);
        Assert.Same(a, DataAsset.Load<TestItemData>("Assets/Items/Shield.asset"));
    }

    // ------------------------------------------------------------------ item 15: localization

    void WriteSampleTable()
    {
        var t = new LocalizationTable();
        t.AddLanguage("en");
        t.AddLanguage("fr");
        t.Set("en", "hello", "Hello");
        t.Set("fr", "hello", "Bonjour");
        t.Set("en", "only.en", "English only");
        t.Set("en", "quote", "Say \"hi\", friend");
        t.Set("fr", "quote", "Dites « salut », l'ami");
        t.Save(Abs("Assets/Localization/Main.strings.csv"));
        Localization.Reload();
    }

    [Fact]
    public void Localization_LookupFallbackAndLanguageChangedEvent()
    {
        WriteSampleTable();

        Assert.Equal("en", Localization.DefaultLanguage);
        Assert.Equal("Hello", Localization.Get("hello"));
        Assert.Equal(new[] { "en", "fr" }, Localization.AvailableLanguages);

        var events = new List<string>();
        Action<string> h = l => events.Add(l);
        Localization.LanguageChanged += h;
        try
        {
            Localization.CurrentLanguage = "fr";
        }
        finally { Localization.LanguageChanged -= h; }

        Assert.Equal(new[] { "fr" }, events);
        Assert.Equal("Bonjour", Localization.Get("hello"));
        Assert.Equal("English only", Localization.Get("only.en"));     // current → default
        Assert.Equal("missing.key", Localization.Get("missing.key"));   // default → key
        Assert.Equal("Dites « salut », l'ami", Localization.Get("quote"));

        Localization.CurrentLanguage = "en";
        Assert.Equal("Say \"hi\", friend", Localization.Get("quote"));
    }

    [Fact]
    public void Localization_PersistsPlayerChoiceAndProjectDefault()
    {
        WriteSampleTable();

        Localization.CurrentLanguage = "fr";
        Assert.True(File.Exists(Localization.PreferencesPath!));

        Localization.Reload();
        Assert.Equal("fr", Localization.CurrentLanguage);

        Localization.SetDefaultLanguage("fr");
        Assert.True(File.Exists(Abs(Localization.SettingsRelativePath)));
        File.Delete(Localization.PreferencesPath!);
        Localization.Reload();
        Assert.Equal("fr", Localization.DefaultLanguage);
        Assert.Equal("fr", Localization.CurrentLanguage);
        Assert.Equal("fr", Localization.AvailableLanguages[0]);
    }

    [Fact]
    public void LocalizationTable_ParsesCsvAndJson()
    {
        var csv = Write("Assets/Localization/Ui.strings.csv",
            "\uFEFFkey,en,es\n# comment,,\nmenu.play,PLAY,JUGAR\n\"menu.multi\",\"Line 1\nLine 2\",\"Línea, uno\"\n");
        var t = LocalizationTable.Load(csv);
        Assert.Equal(new[] { "en", "es" }, t.Languages);
        Assert.Equal("JUGAR", t.Get("es", "menu.play"));
        Assert.Equal("Line 1\nLine 2", t.Get("en", "menu.multi"));
        Assert.Equal("Línea, uno", t.Get("es", "menu.multi"));
        Assert.DoesNotContain("# comment", t.Keys);

        var json = Write("Assets/Localization/Extra.strings.json", "{ \"de\": { \"menu.play\": \"SPIELEN\" }, \"en\": { \"menu.quit\": \"QUIT\" } }");
        var tj = LocalizationTable.Load(json);
        Assert.Equal("SPIELEN", tj.Get("de", "menu.play"));

        Localization.Reload();
        Localization.SetLanguage("de", persist: false);
        Assert.Equal("SPIELEN", Localization.Get("menu.play"));
        Assert.Equal("QUIT", Localization.Get("menu.quit"));
        Assert.Contains("es", Localization.AvailableLanguages);
    }

    [Fact]
    public void LocalizedText_DrivesSiblingUIText_AndFollowsLanguageChanges()
    {
        WriteSampleTable();

        var go = new GameObject("Label");
        var text = new UIText { Text = "placeholder" };
        go.AddBehavior(text);
        var lt = new LocalizedText();
        go.AddBehavior(lt); // OnEnable subscribes
        lt.Key = "hello";
        Assert.Equal("Hello", text.Text);

        Localization.CurrentLanguage = "fr";
        Assert.Equal("Bonjour", text.Text);

        lt.Key = "nope";
        Assert.Equal("Bonjour", text.Text); // unknown key leaves text alone
        lt.Fallback = "Fallback!";
        lt.Apply();
        Assert.Equal("Fallback!", text.Text);

        lt.OnDisable();
        lt.Key = "hello";
        Localization.CurrentLanguage = "en";
        Assert.Equal("Bonjour", text.Text); // no longer follows language changes once disabled
    }

    // ------------------------------------------------------------------ item 8: multi-object editing

    [Fact]
    public void MultiEdit_CommonComponentsAndMixedDetection()
    {
        var a = new GameObject("A");
        var b = new GameObject("B");
        var c = new GameObject("C");
        a.AddBehavior(new MultiEditTestComponent { Speed = 1, Label = "x" });
        b.AddBehavior(new MultiEditTestComponent { Speed = 2, Label = "x" });
        a.AddBehavior(new AssetPathHolderBehavior());

        var ab = new List<GameObject> { a, b };
        var common = MultiObjectEdit.CommonComponentTypes(ab);
        Assert.Contains(typeof(MultiEditTestComponent), common);
        Assert.DoesNotContain(typeof(AssetPathHolderBehavior), common);
        Assert.Equal(1, MultiObjectEdit.UncommonComponentTypeCount(ab));
        Assert.DoesNotContain(typeof(MultiEditTestComponent), MultiObjectEdit.CommonComponentTypes(new List<GameObject> { a, b, c }));

        var comps = MultiObjectEdit.ComponentsOfType(ab, typeof(MultiEditTestComponent)).Cast<object>().ToList();
        var speed = typeof(MultiEditTestComponent).GetProperty(nameof(MultiEditTestComponent.Speed))!;
        var label = typeof(MultiEditTestComponent).GetProperty(nameof(MultiEditTestComponent.Label))!;
        Assert.True(MultiObjectEdit.IsMixed(MultiObjectEdit.ReadValues(comps, speed)));
        Assert.True(MultiObjectEdit.TryGetCommon(MultiObjectEdit.ReadValues(comps, label), out var commonLabel));
        Assert.Equal("x", commonLabel);

        var editable = MultiObjectEdit.EditableProperties(typeof(MultiEditTestComponent)).Select(p => p.Name).ToList();
        Assert.Contains("Speed", editable);
        Assert.Contains("Flag", editable);
        Assert.DoesNotContain("Items", editable);
        Assert.Contains("Items", MultiObjectEdit.UnsupportedProperties(typeof(MultiEditTestComponent)).Select(p => p.Name));
    }

    [Fact]
    public void MultiEdit_ApplyToAll_IsOneUndoStep()
    {
        var a = new GameObject("A");
        var b = new GameObject("B");
        var ca = new MultiEditTestComponent { Speed = 1 };
        var cb = new MultiEditTestComponent { Speed = 2 };
        a.AddBehavior(ca);
        b.AddBehavior(cb);
        SceneService.Add(a);
        SceneService.Add(b);
        UndoService.Clear();

        var speed = typeof(MultiEditTestComponent).GetProperty(nameof(MultiEditTestComponent.Speed))!;
        int changed = MultiObjectEdit.ApplyValue(new object[] { ca, cb }, speed, 5f);
        Assert.Equal(2, changed);
        Assert.Equal(5f, ca.Speed);
        Assert.Equal(5f, cb.Speed);
        Assert.Equal(1, UndoService.UndoCount);

        UndoService.Undo();
        Assert.Equal(1f, ca.Speed);
        Assert.Equal(2f, cb.Speed);

        UndoService.Redo();
        Assert.Equal(5f, ca.Speed);
        Assert.Equal(5f, cb.Speed);
    }

    [Fact]
    public void MultiEdit_TransformAxis_MixedPerAxis_AndKeepsOtherAxes()
    {
        var a = new GameObject("A");
        var b = new GameObject("B");
        a.Transform.Position = new CoreVector3(1, 2, 3);
        b.Transform.Position = new CoreVector3(4, 2, 3);
        SceneService.Add(a);
        SceneService.Add(b);
        UndoService.Clear();

        var pos = typeof(Transform).GetProperty(nameof(Transform.Position))!;
        var targets = new object[] { a.Transform, b.Transform };
        var values = MultiObjectEdit.ReadValues(targets, pos);
        Assert.True(MultiObjectEdit.IsAxisMixed(values, 0, out _));
        Assert.False(MultiObjectEdit.IsAxisMixed(values, 1, out var y));
        Assert.Equal(2, y);

        MultiObjectEdit.ApplyAxis(targets, pos, 1, 9);
        Assert.Equal(1, UndoService.UndoCount);
        Assert.Equal(1, a.Transform.Position.X);
        Assert.Equal(4, b.Transform.Position.X);
        Assert.Equal(9, a.Transform.Position.Y);
        Assert.Equal(9, b.Transform.Position.Y);

        UndoService.Undo();
        Assert.Equal(2, a.Transform.Position.Y);
        Assert.Equal(2, b.Transform.Position.Y);
        Assert.Equal(4, b.Transform.Position.X);
    }

    [Fact]
    public void MultiEdit_ParseAndFormat()
    {
        Assert.True(MultiObjectEdit.TryParse(typeof(float), "1.5", out var f));
        Assert.Equal(1.5f, f);
        Assert.True(MultiObjectEdit.TryParse(typeof(TestItemKind), "rare", out var e));
        Assert.Equal(TestItemKind.Rare, e);
        Assert.False(MultiObjectEdit.TryParse(typeof(int), "abc", out _));
        Assert.Equal("1.5", MultiObjectEdit.Format(1.5f));
        var v = (CoreVector3)MultiObjectEdit.WithAxis(typeof(CoreVector3), new CoreVector3(1, 2, 3), 2, 7);
        Assert.Equal(7, v.Z);
        Assert.Equal(1, v.X);
    }
}
