using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Editor;
using Game_Engine.Core.Rendering;

namespace Game_Engine.Views;

public partial class ScenePanel : UserControl
{
    private sealed record DebugViewItem(RenderDebugMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly DebugViewItem[] s_debugViewItems =
    {
        new(RenderDebugMode.Lit, "Lit"),
        new(RenderDebugMode.Wireframe, "Wireframe"),
        new(RenderDebugMode.Albedo, "Albedo"),
        new(RenderDebugMode.Normals, "Normals"),
        new(RenderDebugMode.Roughness, "Roughness"),
        new(RenderDebugMode.Metallic, "Metallic"),
        new(RenderDebugMode.Depth, "Depth"),
        new(RenderDebugMode.SSAO, "SSAO"),
        new(RenderDebugMode.CsmCascades, "CSM Cascades"),
        new(RenderDebugMode.ToneMapCompare, "ToneMap Compare"),
    };

    public ScenePanel()
    {
        InitializeComponent();

        var debugCombo = this.FindControl<ComboBox>("DebugViewCombo");
        if (debugCombo != null)
        {
            debugCombo.ItemsSource = s_debugViewItems;
            debugCombo.SelectedIndex = 0;
            debugCombo.SelectionChanged += (_, _) =>
            {
                if (debugCombo.SelectedItem is DebugViewItem item)
                {
                    SceneRenderer.DebugViewMode = item.Mode;
                    var scene = this.FindControl<SceneView>("Scene");
                    if (scene != null)
                        scene.DebugViewMode = item.Mode;
                    SceneService.RequestFrame();
                }
            };
        }

        WireSnapControls();
        WireTilePaintToggle();

        ProjectService.ProjectOpened += OnProjectOpened;
        AttachedToVisualTree += (_, _) => TryLoadViewSettings();
        DetachedFromVisualTree += (_, _) =>
        {
            ProjectService.ProjectOpened -= OnProjectOpened;
            TilemapPaintTool.Changed -= SyncTilePaintToggle;
        };

        // Handles flows where a project is already loaded before this panel is created.
        TryLoadViewSettings();
    }

    private void OnProjectOpened()
    {
        TryLoadViewSettings();
    }

    private void TryLoadViewSettings()
    {
        this.FindControl<SceneView>("Scene")?.LoadViewSettings();
    }

    private bool _syncingSnap;

    private void WireSnapControls()
    {
        var scene = this.FindControl<SceneView>("Scene");
        var toggle = this.FindControl<ToggleButton>("SnapToggle");
        var settings = this.FindControl<Button>("SnapSettingsButton");
        var move = this.FindControl<NumericUpDown>("SnapMoveBox");
        var angle = this.FindControl<NumericUpDown>("SnapAngleBox");
        var scale = this.FindControl<NumericUpDown>("SnapScaleBox");
        if (scene == null || toggle == null || move == null || angle == null || scale == null) return;

        void Sync()
        {
            _syncingSnap = true;
            toggle.IsChecked = scene.SnapEnabled;
            move.Value = (decimal)scene.SnapStep;
            angle.Value = (decimal)scene.SnapAngleDegrees;
            scale.Value = (decimal)scene.ScaleSnapIncrement;
            _syncingSnap = false;
        }
        Sync();
        scene.SnapSettingsChanged += Sync;
        if (settings != null) settings.Click += (_, _) => Sync();

        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_syncingSnap) return;
            scene.SnapEnabled = toggle.IsChecked == true;
            EditorSettings.Save();
        };
        move.ValueChanged += (_, e) =>
        {
            if (_syncingSnap || e.NewValue is not decimal d || d <= 0) return;
            scene.SnapStep = (float)d;
            EditorSettings.Save();
        };
        angle.ValueChanged += (_, e) =>
        {
            if (_syncingSnap || e.NewValue is not decimal d || d <= 0) return;
            scene.SnapAngleDegrees = (float)d;
            EditorSettings.Save();
        };
        scale.ValueChanged += (_, e) =>
        {
            if (_syncingSnap || e.NewValue is not decimal d || d <= 0) return;
            scene.ScaleSnapIncrement = (float)d;
            EditorSettings.Save();
        };
    }

    private bool _syncingTilePaint;

    private void WireTilePaintToggle()
    {
        var toggle = this.FindControl<ToggleButton>("TilePaintToggle");
        if (toggle == null) return;
        SyncTilePaintToggle();
        TilemapPaintTool.Changed += SyncTilePaintToggle;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_syncingTilePaint) return;
            if (toggle.IsChecked == true)
            {
                if (TilemapPaintTool.Mode == TilePaintMode.Off)
                    TilemapPaintTool.Mode = TilePaintMode.Brush;
                if (SelectionService.Current?.Behaviors.OfType<Tilemap>().Any() != true)
                    Log.Info("[Tilemap] Select a GameObject with a Tilemap to paint (Inspector → Tilemap shows the palette).");
            }
            else
            {
                TilemapPaintTool.Mode = TilePaintMode.Off;
            }
        };
    }

    private void SyncTilePaintToggle()
    {
        var toggle = this.FindControl<ToggleButton>("TilePaintToggle");
        if (toggle == null) return;
        _syncingTilePaint = true;
        toggle.IsChecked = TilemapPaintTool.Mode != TilePaintMode.Off;
        _syncingTilePaint = false;
    }
}
