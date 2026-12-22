using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Input;
using Game_Engine.Core.Rendering.UI;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class InputUiUpgradeTests : IDisposable
{
    readonly string _tempDir;

    public InputUiUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "InputUiUpgradeTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        Canvas.ClearAll();
        UIEventSystem.Reset();
        InputRebinder.OverridesPathResolver = () => Path.Combine(_tempDir, InputRebinder.OverridesFileName);
        InputRebinder.ResetStateForTests();
        Input.ResetToEngineDefaults();
        Input.ClearAllBindingOverrides();
        Input.ClearAll();
    }

    public void Dispose()
    {
        InputBackends.Set(null!);
        Gamepad.OverwriteStates(ReadOnlySpan<GamepadState>.Empty);
        Input.ClearAll();
        Input.ClearAllBindingOverrides();
        Input.ResetToEngineDefaults();
        Input.SimulateMouseWithTouches = true;
        InputRebinder.ResetStateForTests();
        InputRebinder.OverridesPathResolver = null;
        UIEventSystem.Reset();
        Canvas.ClearAll();
        SceneService.Clear();
        ProjectService.Close();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ── Touch ──

    [Fact]
    public void Touch_Phases_AdvanceAndEmulateMouse()
    {
        Input.FeedTouch(7, 10f, 20f, TouchPhase.Began);
        Input.NewFrame(0.016f);
        Assert.Equal(1, Input.TouchCount);
        var t = Input.GetTouch(0);
        Assert.Equal(7, t.FingerId);
        Assert.Equal(TouchPhase.Began, t.Phase);
        Assert.Equal(new SN.Vector2(10f, 20f), t.Position);
        Assert.True(Input.GetMouse(MouseButton.Left));
        Assert.True(Input.GetMouseDown(MouseButton.Left));
        Assert.Equal(new SN.Vector2(10f, 20f), Input.MousePosition);

        Input.FeedTouch(7, 15f, 26f, TouchPhase.Moved);
        Input.NewFrame(0.016f);
        t = Input.GetTouch(0);
        Assert.Equal(TouchPhase.Moved, t.Phase);
        Assert.Equal(new SN.Vector2(5f, 6f), t.DeltaPosition);
        Assert.Equal(new SN.Vector2(15f, 26f), Input.MousePosition);

        Input.NewFrame(0.016f);
        t = Input.GetTouch(0);
        Assert.Equal(TouchPhase.Stationary, t.Phase);
        Assert.Equal(SN.Vector2.Zero, t.DeltaPosition);

        Input.FeedTouch(7, 15f, 26f, TouchPhase.Ended);
        Input.NewFrame(0.016f);
        Assert.Equal(TouchPhase.Ended, Input.GetTouch(0).Phase);
        Assert.False(Input.GetMouse(MouseButton.Left));
        Assert.True(Input.GetMouseUp(MouseButton.Left));

        Input.NewFrame(0.016f);
        Assert.Equal(0, Input.TouchCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => Input.GetTouch(0));
    }

    [Fact]
    public void Touch_TapWithinOneFrame_StillReportsBeganThenEnded_AndCountsDoubleTap()
    {
        Input.FeedTouch(1, 50f, 50f, TouchPhase.Began);
        Input.FeedTouch(1, 50f, 50f, TouchPhase.Ended);
        Input.NewFrame(0.016f);
        Assert.Equal(TouchPhase.Began, Input.GetTouch(0).Phase);
        Assert.Equal(1, Input.GetTouch(0).TapCount);

        Input.NewFrame(0.016f);
        Assert.Equal(TouchPhase.Ended, Input.GetTouch(0).Phase);

        Input.FeedTouch(2, 55f, 52f, TouchPhase.Began);
        Input.NewFrame(0.05f);
        Assert.Equal(1, Input.TouchCount);
        Assert.Equal(2, Input.GetTouch(0).TapCount);
    }

    [Fact]
    public void Touch_MouseEmulationOff_LeavesMouseAlone_AndTracksTwoFingers()
    {
        Input.SimulateMouseWithTouches = false;
        Input.FeedTouch(1, 10f, 10f, TouchPhase.Began);
        Input.FeedTouch(2, 90f, 10f, TouchPhase.Began);
        Input.NewFrame(0.016f);
        Assert.Equal(2, Input.TouchCount);
        Assert.False(Input.GetMouse(MouseButton.Left));
        Assert.Equal(new[] { 1, 2 }, new[] { Input.GetTouch(0).FingerId, Input.GetTouch(1).FingerId });
    }

    // ── Per-player gamepads ──

    sealed class FakeBackend : IInputBackend
    {
        public readonly GamepadState[] Pads = new GamepadState[Gamepad.MaxPads];
        public void Poll() => Gamepad.OverwriteStates(Pads);
        public GamepadState GetGamepadState(int index) => (uint)index < Pads.Length ? Pads[index] : default;
        public int ConnectedGamepadCount => Pads.Count(p => p.Connected);
        public void SetGamepadVibration(int index, float leftMotor, float rightMotor) { }
    }

    [Fact]
    public void Gamepad_PerPlayer_ButtonsActionsAndAxes_KeepMergedDefault()
    {
        var fake = new FakeBackend();
        fake.Pads[1] = new GamepadState { Connected = true, Buttons = Gamepad.ButtonMask(GamepadButton.A), LeftStickX = 1f };
        InputBackends.Set(fake);

        Input.NewFrame(0.016f);
        Input.PollGamepads();

        Assert.Equal(1, Gamepad.Count);
        Assert.False(Gamepad.IsConnected(0));
        Assert.True(Gamepad.Get(1).Connected);
        Assert.True(Input.GetGamepadButtonDown(GamepadButton.A, 1));
        Assert.False(Input.GetGamepadButton(GamepadButton.A, 0));
        Assert.True(Input.GetAction("Jump", 1));
        Assert.True(Input.GetActionDown("Jump", 1));
        Assert.False(Input.GetAction("Jump", 0));
        Assert.True(Input.GetAction("Jump"));
        Assert.Equal(1f, Input.GetAxisRaw("Horizontal", 1), 3);
        Assert.Equal(0f, Input.GetAxisRaw("Horizontal", 0), 3);
        Assert.Equal(1f, Input.GetGamepadAxis(GamepadAxis.LeftStickX, 1), 3);

        // Keyboard belongs to KeyboardMousePlayer (0) only.
        Input.FeedKeyDown(KeyCode.Space);
        Assert.True(Input.GetAction("Jump", 0));
        Input.FeedKeyUp(KeyCode.Space);

        fake.Pads[1].Buttons = 0;
        Input.NewFrame(0.016f);
        Input.PollGamepads();
        Assert.True(Input.GetGamepadButtonUp(GamepadButton.A, 1));
        Assert.True(Input.GetActionUp("Jump", 1));
        Assert.False(Input.GetAction("Jump", 1));
    }

    // ── Action maps ──

    [Fact]
    public void ActionMaps_DisabledMap_ReportsNotPressed_OtherMapsStillWork()
    {
        Input.SetAction("Submit", new[] { KeyCode.Enter }, Array.Empty<MouseButton>());
        Assert.True(Input.SetActionMap("Submit", "UI"));
        Assert.Equal(Input.DefaultActionMap, Input.GetActionMap("Jump"));

        Input.FeedKeyDown(KeyCode.Space);
        Input.FeedKeyDown(KeyCode.Enter);
        Input.FeedKeyDown(KeyCode.D);
        Assert.True(Input.GetAction("Jump"));
        Assert.True(Input.GetActionDown("Jump"));

        Input.DisableActionMap("Gameplay");
        Assert.False(Input.IsActionMapEnabled("Gameplay"));
        Assert.False(Input.GetAction("Jump"));
        Assert.False(Input.GetActionDown("Jump"));
        Assert.Equal(0f, Input.GetAxisRaw("Horizontal"));
        Assert.True(Input.GetAction("Submit"));
        Assert.Contains("UI", Input.GetActionMapNames());

        Input.EnableActionMap("Gameplay");
        Assert.True(Input.GetAction("Jump"));
        Assert.Equal(1f, Input.GetAxisRaw("Horizontal"));
    }

    [Fact]
    public void ActionMaps_RoundTripThroughProjectFile_AndOldFilesDefaultToGameplay()
    {
        ProjectService.SetRuntime(new Project { Id = Guid.NewGuid(), Name = "MapsProj", RootPath = _tempDir });
        Input.SetAction("Pause", new[] { KeyCode.Escape }, Array.Empty<MouseButton>());
        Input.SetActionMap("Pause", "UI");
        string path = Input.SaveBindingsToProject();
        Assert.Contains("\"map\": \"UI\"", File.ReadAllText(path));

        Input.ResetToEngineDefaults();
        Assert.True(Input.TryLoadBindingsFromProject());
        Assert.Equal("UI", Input.GetActionMap("Pause"));
        Assert.Equal("Gameplay", Input.GetActionMap("Jump"));

        File.WriteAllText(path, "{ \"version\": 1, \"mouseSensitivity\": 0.1, \"actions\": [ { \"name\": \"Legacy\", \"keys\": [\"K\"] } ] }");
        Input.ResetToEngineDefaults();
        Assert.True(Input.TryLoadBindingsFromProject());
        Assert.Equal(Input.DefaultActionMap, Input.GetActionMap("Legacy"));
    }

    // ── Rebinding ──

    [Fact]
    public void Rebinder_CapturesKey_PersistsOverride_AndReloads()
    {
        RebindResult? result = null;
        Input.NewFrame(0.016f);
        Assert.True(InputRebinder.StartListening("Jump", 0, r => result = r));
        Assert.True(InputRebinder.IsListening);

        Input.FeedKeyDown(KeyCode.J);
        Input.NewFrame(0.016f);
        Assert.NotNull(result);
        Assert.True(result!.Value.Completed);
        Assert.Equal(KeyCode.J, result.Value.Key);
        Assert.False(InputRebinder.IsListening);
        Assert.False(Input.GetAction("Jump")); // held capture key is swallowed until released

        Assert.Equal(KeyCode.J, Input.GetEffectiveActionInfo("Jump")!.Keys[0]);
        Assert.Equal(KeyCode.Space, Input.GetActionInfo("Jump")!.Keys[0]); // project binding untouched
        string file = Path.Combine(_tempDir, InputRebinder.OverridesFileName);
        Assert.True(File.Exists(file));
        Assert.Contains("\"J\"", File.ReadAllText(file));

        Input.FeedKeyUp(KeyCode.J);
        Input.NewFrame(0.016f);
        Input.ClearAllBindingOverrides();
        Assert.True(InputRebinder.LoadOverrides());

        Input.FeedKeyDown(KeyCode.J);
        Assert.True(Input.GetAction("Jump"));
        Input.FeedKeyUp(KeyCode.J);
        Input.FeedKeyDown(KeyCode.Space);
        Assert.False(Input.GetAction("Jump"));
    }

    [Fact]
    public void Rebinder_Escape_Cancels_AndKeepsBinding()
    {
        RebindResult? result = null;
        Input.NewFrame(0.016f);
        InputRebinder.StartListening("Interact", 0, r => result = r);
        Input.FeedKeyDown(KeyCode.Escape);
        Input.NewFrame(0.016f);
        Assert.NotNull(result);
        Assert.Equal(RebindOutcome.Canceled, result!.Value.Outcome);
        Assert.Equal(KeyCode.E, Input.GetEffectiveActionInfo("Interact")!.Keys[0]);
    }

    [Fact]
    public void Rebinder_Place_ReplacesSlotAndRemovesDuplicates()
    {
        var list = new List<KeyCode> { KeyCode.A, KeyCode.B, KeyCode.C };
        Assert.Equal(new[] { KeyCode.A, KeyCode.C }, InputRebinder.Place(list, 1, KeyCode.C));
        Assert.Equal(new[] { KeyCode.A, KeyCode.B, KeyCode.C, KeyCode.D }, InputRebinder.Place(list, 9, KeyCode.D));
    }

    // ── Scroll view ──

    static (GameObject Go, UIScrollView Scroll) MakeScroll(float w, float h)
    {
        var go = new GameObject("Scroll");
        SceneService.Add(go);
        go.AddBehavior(new RectTransform { SizeDeltaX = w, SizeDeltaY = h });
        var sv = new UIScrollView();
        go.AddBehavior(sv);
        return (go, sv);
    }

    static GameObject AddRectChild(GameObject parent, string name, float h)
    {
        var c = new GameObject(name);
        parent.AddChild(c);
        c.AddBehavior(new RectTransform { SizeDeltaY = h });
        return c;
    }

    [Fact]
    public void ScrollView_LooseChildrenWithLayout_MoveIntoContent_AndContentSizeIsMeasured()
    {
        var (go, sv) = MakeScroll(200, 100);
        var layout = new UILayoutGroup { Axis = UILayoutAxis.Vertical, Spacing = 8, Padding = 8, ChildHeight = 40 };
        go.AddBehavior(layout);
        var a = AddRectChild(go, "A", 40);
        var b = AddRectChild(go, "B", 40);
        var c = AddRectChild(go, "C", 40);

        sv.Step(0.016f);

        var content = go.Children.Single();
        Assert.Equal(UIScrollView.ContentObjectName, content.Name);
        Assert.Same(content, a.Parent);
        Assert.Same(content, c.Parent);
        Assert.Contains(layout, content.Behaviors);
        Assert.DoesNotContain(layout, go.Behaviors);

        Assert.Equal(152f, sv.EffectiveContentSize, 3);
        Assert.Equal(100f, sv.ViewSize, 3);
        Assert.Equal(152f, RectTransform.FindOn(content)!.SizeDeltaY, 3);

        sv.SetOffset(1000f);
        Assert.Equal(52f, sv.Offset, 3);
        Assert.Equal(52f, RectTransform.FindOn(content)!.AnchoredPositionY, 3);
        // Children keep their own layout positions; only Content moves.
        layout.ApplyLayout();
        Assert.Equal(-56f, RectTransform.FindOn(b)!.AnchoredPositionY, 3);
    }

    [Fact]
    public void ScrollView_SingleLegacyChild_IsContent_ManualSizeStillAvailable()
    {
        var (go, sv) = MakeScroll(200, 100);
        var only = AddRectChild(go, "List", 300);
        sv.Step(0.016f);
        Assert.Same(only, sv.Content);
        Assert.Single(go.Children);
        Assert.Equal(300f, sv.EffectiveContentSize, 3);

        sv.AutoContentSize = false;
        sv.ContentSize = 400f;
        sv.Step(0.016f);
        Assert.Equal(400f, sv.EffectiveContentSize, 3);
        Assert.Equal(300f, sv.MaxOffset, 3);
    }

    [Fact]
    public void ScrollView_ElasticDrag_OvershootsThenSpringsBack()
    {
        var (go, sv) = MakeScroll(200, 100);
        AddRectChild(go, "List", 300);
        sv.Step(0.016f);

        Input.FeedMouseButtonDown(MouseButton.Left);
        sv.OnDrag(new SN.Vector2(0f, 200f)); // drag down past the top
        Assert.True(sv.Offset < 0f && sv.Offset > -200f);

        Input.FeedMouseButtonUp(MouseButton.Left);
        sv.OnEndDrag();
        for (int i = 0; i < 120; i++) sv.Step(1f / 60f);
        Assert.Equal(0f, sv.Offset, 2);
    }

    // ── Spatial navigation ──

    [Fact]
    public void SpatialNavigation_PicksNearestInDirection()
    {
        var centres = new List<SN.Vector2>
        {
            new(0, 0),     // 0
            new(100, 40),  // 1 right but off-axis
            new(150, 0),   // 2 right, on-axis
            new(0, 120),   // 3 above
            new(-80, -90), // 4 below-left
        };
        Assert.Equal(2, UIEventSystem.FindSpatialNeighbor(centres, 0, new SN.Vector2(1, 0)));
        Assert.Equal(3, UIEventSystem.FindSpatialNeighbor(centres, 0, new SN.Vector2(0, 1)));
        Assert.Equal(4, UIEventSystem.FindSpatialNeighbor(centres, 0, new SN.Vector2(0, -1)));
        Assert.Equal(-1, UIEventSystem.FindSpatialNeighbor(centres, 2, new SN.Vector2(1, 0)));
    }

    static UIPanel AddFocusable(GameObject parent, string name, float x, float y)
    {
        var go = new GameObject(name);
        parent.AddChild(go);
        go.AddBehavior(new RectTransform { AnchoredPositionX = x, AnchoredPositionY = y, SizeDeltaX = 80, SizeDeltaY = 40 });
        var p = new UIPanel { Focusable = true };
        go.AddBehavior(p);
        return p;
    }

    static GameObject MakeOverlayCanvas()
    {
        var root = new GameObject("Canvas");
        SceneService.Add(root);
        root.AddBehavior(new RectTransform { AnchorMinX = 0, AnchorMinY = 0, AnchorMaxX = 1, AnchorMaxY = 1, SizeDeltaX = 0, SizeDeltaY = 0 });
        root.AddBehavior(new Canvas { ScaleMode = CanvasScaleMode.ConstantPixelSize });
        return root;
    }

    static void Press(KeyCode key)
    {
        Input.NewFrame(0.016f);
        Input.FeedKeyDown(key);
        UIEventSystem.ProcessEvents(800, 600);
        Input.FeedKeyUp(key);
    }

    [Fact]
    public void FocusNavigation_UsesExplicitOverride_ThenSpatialNeighbor()
    {
        var root = MakeOverlayCanvas();
        var a = AddFocusable(root, "A", -150, 0);
        var b = AddFocusable(root, "B", 150, 0);
        var c = AddFocusable(root, "C", -150, -120);
        Input.FeedViewportSize(800, 600);
        Input.FeedMousePosition(-1000, -1000);

        UIEventSystem.Focus(a);
        Press(KeyCode.RightArrow);
        Assert.Same(b, UIEventSystem.FocusedElement);

        UIEventSystem.Focus(a);
        a.NavigateRight = "C";
        Press(KeyCode.RightArrow);
        Assert.Same(c, UIEventSystem.FocusedElement);

        Press(KeyCode.UpArrow);
        Assert.Same(a, UIEventSystem.FocusedElement);
    }

    // ── Grid layout / content size fitter ──

    [Fact]
    public void GridLayout_FixedColumns_PlacesCellsAndFitterSizesToGrid()
    {
        var root = new GameObject("Grid");
        SceneService.Add(root);
        root.AddBehavior(new RectTransform { SizeDeltaX = 400, SizeDeltaY = 50 });
        var grid = new UIGridLayoutGroup
        {
            CellWidth = 100, CellHeight = 50, SpacingX = 10, SpacingY = 10, Padding = 5,
            Constraint = UIGridConstraint.FixedColumnCount, ConstraintCount = 3
        };
        root.AddBehavior(grid);
        var kids = Enumerable.Range(0, 5).Select(i => AddRectChild(root, "Cell" + i, 10)).ToList();
        var fitter = new UIContentSizeFitter { VerticalFit = UIFitMode.PreferredSize, HorizontalFit = UIFitMode.PreferredSize };
        root.AddBehavior(fitter);

        grid.ApplyLayout();
        var r4 = RectTransform.FindOn(kids[4])!;
        Assert.Equal(115f, r4.AnchoredPositionX, 3);
        Assert.Equal(-65f, r4.AnchoredPositionY, 3);
        Assert.Equal(100f, r4.SizeDeltaX, 3);
        Assert.Equal(0f, r4.AnchorMinX, 3);
        Assert.Equal(1f, r4.AnchorMaxY, 3);

        Assert.Equal(new SN.Vector2(330f, 120f), grid.GetPreferredSize(0f));
        fitter.ApplyFit();
        var self = RectTransform.FindOn(root)!;
        Assert.Equal(330f, self.SizeDeltaX, 3);
        Assert.Equal(120f, self.SizeDeltaY, 3);

        grid.StartCorner = UIGridCorner.LowerRight;
        grid.ApplyLayout();
        Assert.Equal(-115f, r4.AnchoredPositionX, 3);
        Assert.Equal(65f, r4.AnchoredPositionY, 3);
        Assert.Equal(1f, r4.AnchorMinX, 3);
        Assert.Equal(0f, r4.AnchorMinY, 3);
    }

    [Fact]
    public void GridLayout_Flexible_FitsColumnsToWidth()
    {
        var grid = new UIGridLayoutGroup { CellWidth = 100, SpacingX = 10, Padding = 5 };
        // inner width 330 - 10 + 10 = 330 → 3 columns of 110
        Assert.Equal((3, 2), grid.GetGridSize(5, 330f));
        Assert.Equal((1, 5), grid.GetGridSize(5, 50f));
    }

    // ── World-space canvases ──

    [Fact]
    public void WorldCanvas_RayPlaneHit_MapsToCanvasPixels_AndRoutesToElement()
    {
        var root = new GameObject("WorldUI");
        SceneService.Add(root);
        root.Transform.Position = new Game_Engine.Core.Vector3(0, 0, -5);
        root.AddBehavior(new RectTransform { AnchorMinX = 0, AnchorMinY = 0, AnchorMaxX = 1, AnchorMaxY = 1, SizeDeltaX = 0, SizeDeltaY = 0 });
        var canvas = new Canvas
        {
            RenderMode = CanvasRenderMode.WorldSpace,
            WorldSizeX = 5, WorldSizeY = 3, ReferenceResolutionX = 1920, ReferenceResolutionY = 1080
        };
        root.AddBehavior(canvas);
        var panelGo = new GameObject("Panel");
        root.AddChild(panelGo);
        panelGo.AddBehavior(new RectTransform { AnchorMinX = 0, AnchorMinY = 0, AnchorMaxX = 0.5f, AnchorMaxY = 1, SizeDeltaX = 0, SizeDeltaY = 0 });
        var panel = new UIPanel();
        panelGo.AddBehavior(panel);

        var origin = new SN.Vector3(1f, 0.5f, 0f);
        var dir = new SN.Vector3(0f, 0f, -1f);
        Assert.True(canvas.TryRaycastWorld(origin, dir, out var p, out float dist));
        Assert.Equal(384f, p.X, 2);
        Assert.Equal(180f, p.Y, 2);
        Assert.Equal(5f, dist, 3);

        Assert.False(canvas.TryRaycastWorld(new SN.Vector3(-1f, 0.5f, 0f), dir, out _, out _));
        Assert.False(canvas.TryRaycastWorld(origin, -dir, out _, out _));

        var world = Canvas.GetWorldSpaceCanvases();
        Assert.Single(world);
        Assert.Empty(Canvas.GetScreenSpaceCanvases());
        Assert.Same(panel, UIEventSystem.RaycastWorldCanvases(world, origin, dir, out float d2));
        Assert.Equal(5f, d2, 3);
        // Right half of the canvas has no element.
        Assert.Null(UIEventSystem.RaycastWorldCanvases(world, new SN.Vector3(4f, 0.5f, 0f), dir, out _));
    }

    [Fact]
    public void Canvas_ScreenSpaceList_IsSortedBySortOrder()
    {
        var a = new GameObject("A"); SceneService.Add(a);
        a.AddBehavior(new RectTransform());
        var ca = new Canvas { SortOrder = 5 };
        a.AddBehavior(ca);
        var b = new GameObject("B"); SceneService.Add(b);
        b.AddBehavior(new RectTransform());
        var cb = new Canvas { SortOrder = 1 };
        b.AddBehavior(cb);

        var list = Canvas.GetScreenSpaceCanvases();
        Assert.Equal(new[] { cb, ca }, list.ToArray());
    }
}
