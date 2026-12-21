using System;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Events;
using Game_Engine.Core.Input;
using Xunit;

namespace Engine.Tests;

/// <summary>Receiver used by the EngineEvent tests.</summary>
public sealed class EventProbe : Behavior
{
    public int PingCount { get; private set; }
    public float LastFloat { get; private set; }
    public string LastString { get; private set; } = "";
    public bool LastBool { get; private set; }
    public int LastInt { get; private set; }

    public void Ping() => PingCount++;
    public void SetFloat(float v) => LastFloat = v;
    public void SetString(string v) => LastString = v;
    public void SetBool(bool v) => LastBool = v;
    public void SetInt(int v) => LastInt = v;
}

[Collection("EngineStaticState")]
public sealed class TextAndEventsTests : IDisposable
{
    readonly string _tempDir;

    public TextAndEventsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TextEvents_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        ClipboardBridge.Reset();
        ClipboardBridge.UseSystemClipboard = false;
        Input.DiscardFieldEdits();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "TextEvents",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        SceneService.Clear();
        ClipboardBridge.Reset();
        Input.DiscardFieldEdits();
        UIText.ClearFontCache();
        DefaultFontGenerator.ResetCache(clearExtraCharacters: true);
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ── Rich text parsing ──────────────────────────────────────────────

    [Fact]
    public void RichText_PlainText_IsOneRun()
    {
        var runs = RichTextParser.Parse("Hello world");
        var run = Assert.Single(runs);
        Assert.Equal("Hello world", run.Text);
        Assert.False(run.Bold);
        Assert.False(run.Italic);
        Assert.Null(run.Color);
        Assert.Null(run.Size);
    }

    [Fact]
    public void RichText_NestedTags_StackAndUnwind()
    {
        var runs = RichTextParser.Parse("a<b>b<i>c</i>d</b>e");
        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, runs.Select(r => r.Text));
        Assert.Equal(new[] { false, true, true, true, false }, runs.Select(r => r.Bold));
        Assert.Equal(new[] { false, false, true, false, false }, runs.Select(r => r.Italic));
    }

    [Fact]
    public void RichText_Colors_HexAlphaAndNamed()
    {
        var runs = RichTextParser.Parse("<color=#FF0000>r<color=#00FF0080>g</color></color><color=blue>b</color>");
        Assert.Equal(3, runs.Count);
        Assert.Equal(Color.FromArgb(255, 255, 0, 0), runs[0].Color);
        Assert.Equal(Color.FromArgb(0x80, 0, 255, 0), runs[1].Color);
        Assert.Equal(Colors.Blue, runs[2].Color);
    }

    [Fact]
    public void RichText_Sizes_AbsoluteAndPercentNest()
    {
        var runs = RichTextParser.Parse("x<size=40>big<size=50%>half</size></size>y", baseSize: 24f);
        Assert.Equal(new[] { "x", "big", "half", "y" }, runs.Select(r => r.Text));
        Assert.Null(runs[0].Size);
        Assert.Equal(40f, runs[1].Size);
        Assert.Equal(20f, runs[2].Size);
        Assert.Null(runs[3].Size);
    }

    [Fact]
    public void RichText_UnknownAndStrayTags_StayLiteral()
    {
        var runs = RichTextParser.Parse("<u>under</u> </b> <color=nope>x</color> a<b");
        Assert.Equal("<u>under</u> </b> <color=nope>x</color> a<b", string.Concat(runs.Select(r => r.Text)));
        Assert.All(runs, r => Assert.False(r.Bold));
    }

    [Fact]
    public void RichText_UnclosedTag_RunsToEnd()
    {
        var runs = RichTextParser.Parse("a<b>bold <color=#00FF00>green");
        Assert.Equal("a", runs[0].Text);
        Assert.True(runs[1].Bold);
        Assert.Equal("bold ", runs[1].Text);
        Assert.True(runs[2].Bold);
        Assert.Equal(Color.FromRgb(0, 255, 0), runs[2].Color);
        Assert.Equal("a" + "bold green", RichTextParser.StripTags("a<b>bold <color=#00FF00>green"));
    }

    // ── Default font + dynamic glyphs ──────────────────────────────────

    [Fact]
    public void DefaultFont_ContainsLatinExtendedAndPunctuation()
    {
        var font = UIText.ResolveFont("");
        Assert.NotNull(font);
        foreach (char c in "Aé ßŁ€…“”‘’–—•ñÿĀž")
            Assert.True(font!.Glyphs.ContainsKey(c), $"missing U+{(int)c:X4} '{c}'");
        Assert.True(font!.Glyphs[(int)'é'].Advance > 0f);

        string fnt = Path.Combine(_tempDir, "Assets", "Standard Assets", "Fonts", "Default.fnt");
        Assert.True(File.Exists(fnt));
        Assert.Contains("charset=\"" + DefaultFontGenerator.GeneratedTag + "\"", File.ReadAllText(fnt));
    }

    [Fact]
    public void DefaultFont_LegacyAsciiFont_IsUpgraded()
    {
        string dir = Path.Combine(_tempDir, "Assets", "Standard Assets", "Fonts");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Default.fnt"),
            "info face=\"Segoe UI\" size=96 bold=0 italic=0 charset=\"\" unicode=1\n" +
            "common lineHeight=128 base=104 scaleW=64 scaleH=64 pages=1\n" +
            "page id=0 file=\"Default.png\"\nchars count=1\n" +
            "char id=65 x=0 y=0 width=10 height=10 xoffset=0 yoffset=0 xadvance=10 page=0 chnl=15\n");
        File.WriteAllBytes(Path.Combine(dir, "Default.png"), Array.Empty<byte>());

        var font = UIText.ResolveFont("");
        Assert.NotNull(font);
        Assert.True(font!.Glyphs.ContainsKey('Ł'));
        Assert.True(DefaultFontGenerator.IsGeneratedFont(Path.Combine(dir, "Default.fnt")));
    }

    [Fact]
    public void DefaultFont_DynamicGlyphs_AddedOnFlush()
    {
        var font = UIText.ResolveFont("");
        Assert.NotNull(font);
        Assert.NotNull(font!.Dynamic);
        const int greek = 0x03A9; // Ω
        const int cyr = 0x0416;   // Ж
        Assert.False(font.Glyphs.ContainsKey(greek));
        int rev = font.Dynamic!.Revision;

        // Drawing text that needs a missing glyph queues it; '?' stands in until the flush.
        Assert.True(font.TryGetGlyphOrFallback(greek, out var stand));
        Assert.Equal((int)'?', stand.Id);
        DefaultFontGenerator.AddCharacters("\u0416");
        Assert.True(DynamicFontAtlas.HasPending);

        int added = DefaultFontGenerator.FlushPendingGlyphs();
        Assert.True(added >= 2);
        Assert.True(font.Glyphs.ContainsKey(greek));
        Assert.True(font.Glyphs.ContainsKey(cyr));
        Assert.True(font.Dynamic.Revision > rev);
        Assert.True(DynamicFontAtlas.TryGet(font.AtlasTexture, out var atlas));
        Assert.Same(font.Dynamic, atlas);

        var g = font.Glyphs[greek];
        Assert.InRange(g.U1, g.U0, 1f);
        Assert.InRange(g.V1, g.V0, 1f);
        Assert.True(g.Advance > 0f);
        Assert.Equal(0, DefaultFontGenerator.FlushPendingGlyphs());
    }

    [Fact]
    public void DefaultFont_AtlasGrows_WhenFull()
    {
        var font = UIText.ResolveFont("");
        Assert.NotNull(font?.Dynamic);
        var atlas = font!.Dynamic!;
        int h0 = atlas.Height;
        var tex0 = font.AtlasTexture;
        // CJK ideographs are wide; a few hundred overflow the first atlas page.
        var cps = Enumerable.Range(0x4E00, 300).ToList();
        int added = atlas.AddGlyphs(cps);
        if (added < 50) return; // no CJK-capable system font on this machine
        Assert.True(atlas.Height > h0);
        Assert.NotSame(tex0, font.AtlasTexture);
        Assert.Equal(atlas.Height, font.AtlasTexture!.Height);
        Assert.True(DynamicFontAtlas.TryGet(font.AtlasTexture, out _));
        foreach (var g in font.Glyphs.Values)
            Assert.InRange(g.V1, 0f, 1.0001f);
    }

    [Fact]
    public void UIText_RichLayout_BoldItalicColorSize()
    {
        var root = new GameObject("Canvas");
        SceneService.Add(root);
        var go = new GameObject("Label");
        root.AddChild(go);
        go.AddBehavior(new RectTransform { SizeDeltaX = 400, SizeDeltaY = 100 });
        var text = new UIText { Text = "a<b>b</b><i>i</i><color=#FF0000>r</color><size=48>S</size>", FontSize = 24f, WordWrap = false };
        go.AddBehavior(text);

        var rect = new RectTransform.Rect(0, 0, 400, 100);
        var data = text.GetDrawData(in rect);
        // a, b (x2 for fake bold), i, r, S
        Assert.Equal(6, data.QuadCount);
        var quads = data.Quads.Take(data.QuadCount).ToArray();
        Assert.Equal(quads[1].X0 + Math.Max(1f, 24f / 32f), quads[2].X0, 3);
        Assert.Equal(0f, quads[0].SkewX);
        Assert.True(quads[3].SkewX > 0f);
        Assert.Equal(1f, quads[4].R, 3);
        Assert.Equal(0f, quads[4].G, 3);
        float hSmall = quads[0].Y1 - quads[0].Y0;
        float hBig = quads[5].Y1 - quads[5].Y0;
        Assert.Equal(2f, hBig / hSmall, 2);

        text.RichText = false;
        data = text.GetDrawData(in rect);
        int visible = text.Text.Count(c => c != ' ');
        Assert.Equal(visible, data.QuadCount);

        var (w, h) = UIText.MeasureText(UIText.ResolveFont("")!, "<size=48>S</size>", 24f);
        Assert.True(h >= 48f - 0.01f);
        Assert.True(w > 0f);
    }

    [Fact]
    public void UIText_WordWrap_UsesRunWidths()
    {
        var font = UIText.ResolveFont("");
        Assert.NotNull(font);
        var (oneW, oneH) = UIText.MeasureText(font!, "hello world again", 24f);
        var (wrapW, wrapH) = UIText.MeasureText(font!, "hello world again", 24f, maxWidth: oneW * 0.6f);
        Assert.True(wrapH >= oneH * 2f - 0.01f);
        Assert.True(wrapW <= oneW * 0.6f + 0.01f);
    }

    // ── Input field selection + clipboard ─────────────────────────────

    static UIInputField NewField(string text)
    {
        var go = new GameObject("Field");
        go.AddBehavior(new RectTransform { SizeDeltaX = 300, SizeDeltaY = 40 });
        var f = new UIInputField();
        go.AddBehavior(f);
        SceneService.Add(go);
        f.Text = text;
        f.Focus();
        return f;
    }

    [Fact]
    public void InputField_ShiftArrowsAndHomeEnd_Select()
    {
        var f = NewField("hello world");
        Assert.Equal(11, f.CaretPosition);
        f.ApplyEdit(new FieldEdit(FieldEditKind.Left, shift: true));
        f.ApplyEdit(new FieldEdit(FieldEditKind.Left, shift: true));
        Assert.Equal("ld", f.SelectedText);

        f.ApplyEdit(new FieldEdit(FieldEditKind.Left, shift: true, ctrl: true));
        Assert.Equal("world", f.SelectedText);

        f.ApplyEdit(new FieldEdit(FieldEditKind.Home, shift: true));
        Assert.Equal("hello world", f.SelectedText);
        Assert.Equal(0, f.SelectionStart);

        f.ApplyEdit(new FieldEdit(FieldEditKind.Right));
        Assert.False(f.HasSelection);
        Assert.Equal(11, f.CaretPosition);

        f.ApplyEdit(new FieldEdit(FieldEditKind.Home));
        f.ApplyEdit(new FieldEdit(FieldEditKind.End, shift: true));
        Assert.Equal("hello world", f.SelectedText);

        f.ApplyEdit(FieldEdit.Type('X'));
        Assert.Equal("X", f.Text);
        Assert.False(f.HasSelection);
    }

    [Fact]
    public void InputField_CtrlA_CopyCutPaste_UseFallbackClipboard()
    {
        var f = NewField("alpha beta");
        f.Select(0, 5);
        f.ApplyEdit(new FieldEdit(FieldEditKind.Copy, ctrl: true));
        Assert.Equal("alpha", ClipboardBridge.FallbackText);
        Assert.Equal("alpha beta", f.Text);

        f.Select(5, 10);
        f.ApplyEdit(new FieldEdit(FieldEditKind.Cut, ctrl: true));
        Assert.Equal(" beta", ClipboardBridge.FallbackText);
        Assert.Equal("alpha", f.Text);
        Assert.Equal(5, f.CaretPosition);

        f.CaretPosition = 0;
        f.ApplyEdit(new FieldEdit(FieldEditKind.Paste, ctrl: true));
        Assert.Equal(" betaalpha", f.Text);
        Assert.Equal(5, f.CaretPosition);

        f.ApplyEdit(new FieldEdit(FieldEditKind.SelectAll, ctrl: true));
        Assert.Equal(" betaalpha", f.SelectedText);
        ClipboardBridge.FallbackText = "line1\r\nline2";
        f.Paste();
        Assert.Equal("line1line2", f.Text);
    }

    [Fact]
    public void InputField_QueuedKeys_MapCtrlAndShift()
    {
        var f = NewField("abc");
        Input.DiscardFieldEdits();
        Input.PushFieldEdit(KeyCode.A, shift: false, ctrl: true);
        Assert.True(Input.TryDequeueFieldEdit(out var edit));
        Assert.Equal(FieldEditKind.SelectAll, edit.Kind);
        f.ApplyEdit(edit);
        Assert.Equal("abc", f.SelectedText);

        Assert.True(Input.TryMapFieldEdit(KeyCode.C, false, true, out var copy));
        Assert.Equal(FieldEditKind.Copy, copy.Kind);
        Assert.True(Input.TryMapFieldEdit(KeyCode.D1, true, false, out var bang));
        Assert.Equal('!', bang.Char);
        Assert.False(Input.TryMapFieldEdit(KeyCode.S, false, true, out _));
        Assert.True(Input.TryMapFieldEdit(KeyCode.Insert, true, false, out var paste));
        Assert.Equal(FieldEditKind.Paste, paste.Kind);
    }

    [Fact]
    public void InputField_ClipboardHandlers_OverrideFallback()
    {
        string? written = null;
        ClipboardBridge.SetTextHandler = s => written = s;
        ClipboardBridge.GetTextHandler = () => "42";
        var f = NewField("");
        f.ContentType = InputFieldContentType.IntegerNumber;
        f.Paste();
        Assert.Equal("42", f.Text);
        f.SelectAll();
        f.Copy();
        Assert.Equal("42", written);

        ClipboardBridge.GetTextHandler = () => "x-1.5";
        f.Paste();
        Assert.Equal("-15", f.Text);
    }

    [Fact]
    public void InputField_Password_BlocksCopy_AndLimitApplies()
    {
        var f = NewField("secret");
        f.ContentType = InputFieldContentType.Password;
        f.SelectAll();
        ClipboardBridge.FallbackText = "unchanged";
        f.Copy();
        f.Cut();
        Assert.Equal("unchanged", ClipboardBridge.FallbackText);
        Assert.Equal("secret", f.Text);

        f.ContentType = InputFieldContentType.Standard;
        f.CharacterLimit = 8;
        f.CaretPosition = 6;
        f.InsertText("12345");
        Assert.Equal("secret12", f.Text);
    }

    [Fact]
    public void InputField_DoubleClickWordSelection_AndIndexFromX()
    {
        var f = NewField("one two three");
        f.SelectWordAt(5);
        Assert.Equal("two", f.SelectedText);

        var rect = new RectTransform.Rect(0, 0, 300, 40);
        f.GetDrawData(in rect);
        Assert.Equal(0, f.GetCharacterIndexAt(-50f));
        Assert.Equal(f.Text.Length, f.GetCharacterIndexAt(10000f));
        int mid = f.GetCharacterIndexAt(14f + 1f);
        Assert.InRange(mid, 0, 1);
    }

    [Fact]
    public void InputField_SelectionHighlight_Drawn()
    {
        var f = NewField("highlight me");
        var rect = new RectTransform.Rect(0, 0, 300, 40);
        int plain = f.GetDrawData(in rect).QuadCount;
        f.Select(0, 4);
        var data = f.GetDrawData(in rect);
        Assert.Equal(plain + 1, data.QuadCount);
        var c = f.SelectionColor;
        Assert.Contains(data.Quads.Take(data.QuadCount), q => q.Texture == null
            && Math.Abs(q.B - c.B / 255f) < 0.01f && Math.Abs(q.A - c.A / 255f) < 0.01f);
    }

    // ── EngineEvent ────────────────────────────────────────────────────

    [Fact]
    public void EngineEvent_StaticAndDynamicArgs_Invoke()
    {
        var owner = new GameObject("Owner");
        var target = new GameObject("Target");
        SceneService.Add(owner);
        SceneService.Add(target);
        var probe = new EventProbe();
        target.AddBehavior(probe);

        var ev = new EngineEvent<float> { Owner = owner };
        ev.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.Ping));
        var s = ev.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.SetString), EngineEventArgKind.String);
        s.StringArg = "fixed";
        var i = ev.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.SetInt), EngineEventArgKind.Int);
        i.IntArg = 7;
        ev.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.SetFloat), EngineEventArgKind.Dynamic);
        ev.AddPersistentListener(target, EngineEvent.GameObjectComponent, "set_Name", EngineEventArgKind.Dynamic);
        float runtime = 0f;
        ev.AddListener(v => runtime = v);

        ev.Invoke(0.75f);

        Assert.Equal(1, probe.PingCount);
        Assert.Equal("fixed", probe.LastString);
        Assert.Equal(7, probe.LastInt);
        Assert.Equal(0.75f, probe.LastFloat);
        Assert.Equal("0.75", target.Name);
        Assert.Equal(0.75f, runtime);

        var plain = new EngineEvent { Owner = owner };
        var b = plain.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.SetBool), EngineEventArgKind.Bool);
        b.BoolArg = true;
        plain.Invoke();
        Assert.True(probe.LastBool);

        var methods = EngineEvent.GetCandidateMethods(target, typeof(float));
        Assert.Contains(methods, m => m.MethodName == nameof(EventProbe.SetFloat) && m.ArgKind == EngineEventArgKind.Dynamic);
        Assert.Contains(methods, m => m.MethodName == nameof(EventProbe.Ping) && m.ArgKind == EngineEventArgKind.None);
        Assert.DoesNotContain(methods, m => m.MethodName == "Start");
    }

    [Fact]
    public void EngineEvent_JsonRoundTrip_KeepsListeners()
    {
        var owner = new GameObject("Owner");
        var target = new GameObject("Target");
        SceneService.Add(owner);
        SceneService.Add(target);
        var ev = new EngineEvent<int> { Owner = owner };
        var l = ev.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.SetString), EngineEventArgKind.String);
        l.StringArg = "hi";
        string json = ev.ToJson(owner);
        Assert.Contains("SetString", json);

        var back = EngineEvent.FromJson(json, typeof(EngineEvent<int>));
        Assert.IsType<EngineEvent<int>>(back);
        var bl = Assert.Single(back.Listeners);
        Assert.Equal("hi", bl.StringArg);
        Assert.Equal(EngineEventArgKind.String, bl.ArgKind);
        Assert.Same(target, bl.ResolveTarget(owner));
        Assert.Equal("", new EngineEvent().ToJson());
    }

    [Fact]
    public void UIButton_Click_InvokesPersistedEvent()
    {
        var target = new GameObject("Target");
        SceneService.Add(target);
        var probe = new EventProbe();
        target.AddBehavior(probe);

        var btnGo = new GameObject("Button");
        SceneService.Add(btnGo);
        btnGo.AddBehavior(new RectTransform());
        var button = new UIButton();
        btnGo.AddBehavior(button);
        button.OnClickEvent.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.Ping));
        int code = 0;
        button.OnClick += () => code++;

        button.OnPointerClick();
        Assert.Equal(1, probe.PingCount);
        Assert.Equal(1, code);

        button.Interactable = false;
        button.OnPointerClick();
        Assert.Equal(1, probe.PingCount);
    }

    [Fact]
    public void UIToggle_And_Slider_DynamicEvents_FireAfterStart()
    {
        var target = new GameObject("Target");
        SceneService.Add(target);
        var probe = new EventProbe();
        target.AddBehavior(probe);

        var tgo = new GameObject("Toggle");
        SceneService.Add(tgo);
        tgo.AddBehavior(new RectTransform());
        var toggle = new UIToggle();
        tgo.AddBehavior(toggle);
        toggle.OnValueChangedEvent.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.SetBool), EngineEventArgKind.Dynamic);

        toggle.IsOn = true; // before Start: scene load / edit mode, no wired calls
        Assert.False(probe.LastBool);
        toggle.IsOn = false;
        toggle.__Start();
        toggle.OnPointerClick();
        Assert.True(probe.LastBool);

        var sgo = new GameObject("Slider");
        SceneService.Add(sgo);
        sgo.AddBehavior(new RectTransform());
        var slider = new UISlider { MinValue = 0f, MaxValue = 10f };
        sgo.AddBehavior(slider);
        slider.OnValueChangedEvent.AddPersistentListener(target, typeof(EventProbe).FullName!, nameof(EventProbe.SetFloat), EngineEventArgKind.Dynamic);
        slider.__Start();
        slider.Value = 4f;
        Assert.Equal(4f, probe.LastFloat);
        slider.SetValueWithoutNotify(9f);
        Assert.Equal(4f, probe.LastFloat);
    }

    [Fact]
    public void EngineEvent_SceneSaveLoad_ResolvesTargets()
    {
        var canvas = new GameObject("Canvas");
        SceneService.Add(canvas);
        var btnGo = new GameObject("Button");
        canvas.AddChild(btnGo);
        btnGo.AddBehavior(new RectTransform());
        var button = new UIButton();
        btnGo.AddBehavior(button);

        var labelGo = new GameObject("Label");
        canvas.AddChild(labelGo);
        labelGo.AddBehavior(new RectTransform());
        labelGo.AddBehavior(new UIText { Text = "Idle" });

        var door = new GameObject("Door");
        SceneService.Add(door);

        button.OnClickEvent.Owner = btnGo;
        var setText = button.OnClickEvent.AddPersistentListener(labelGo, typeof(UIText).FullName!, "set_Text", EngineEventArgKind.String);
        setText.StringArg = "Clicked";
        var hide = button.OnClickEvent.AddPersistentListener(door, EngineEvent.GameObjectComponent, "set_Enabled", EngineEventArgKind.Bool);
        hide.BoolArg = false;

        var tgo = new GameObject("Trigger");
        SceneService.Add(tgo);
        var trigger = new TriggerVolume();
        tgo.AddBehavior(trigger);
        trigger.OnEnterEvent.Owner = tgo;
        trigger.OnEnterEvent.AddPersistentListener(door, EngineEvent.GameObjectComponent, "set_Name", EngineEventArgKind.String).StringArg = "Opened";

        string path = Path.Combine(_tempDir, "events.scene");
        SceneService.SaveToFile(path);
        SceneService.Clear();
        SceneService.LoadFromFile(path);

        var all = SceneService.Root.SelectMany(Flatten).ToList();
        var loadedButton = all.SelectMany(g => g.Behaviors).OfType<UIButton>().Single();
        var loadedLabel = all.SelectMany(g => g.Behaviors).OfType<UIText>().Single();
        var loadedDoor = all.Single(g => g.Name == "Door");
        var loadedTrigger = all.SelectMany(g => g.Behaviors).OfType<TriggerVolume>().Single();

        Assert.Equal(2, loadedButton.OnClickEvent.Listeners.Count);
        Assert.Same(loadedButton.gameObject, loadedButton.OnClickEvent.Owner);
        Assert.Same(loadedLabel.gameObject, loadedButton.OnClickEvent.Listeners[0].ResolveTarget(loadedButton.gameObject));
        Assert.Same(loadedDoor, loadedButton.OnClickEvent.Listeners[1].ResolveTarget(loadedButton.gameObject));

        loadedButton.OnPointerClick();
        Assert.Equal("Clicked", loadedLabel.Text);
        Assert.False(loadedDoor.Enabled);

        var enter = Assert.Single(loadedTrigger.OnEnterEvent.Listeners);
        Assert.Equal("Opened", enter.StringArg);
        Assert.Same(loadedDoor, enter.ResolveTarget(loadedTrigger.gameObject));
    }

    static System.Collections.Generic.IEnumerable<GameObject> Flatten(GameObject go)
    {
        yield return go;
        foreach (var c in go.Children)
            foreach (var d in Flatten(c))
                yield return d;
    }
}
