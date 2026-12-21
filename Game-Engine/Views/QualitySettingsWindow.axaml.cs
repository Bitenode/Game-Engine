#nullable enable
using System;
using System.Globalization;
using Avalonia.Controls;
using Game_Engine.Core;
using Game_Engine.Core.Rendering;

namespace Game_Engine.Views;

public partial class QualitySettingsWindow : Window
{
    static readonly int[] ShadowResolutions = { 256, 512, 1024, 2048, 4096 };
    static readonly QualityLevel[] Levels =
        { QualityLevel.Low, QualityLevel.Medium, QualityLevel.High, QualityLevel.Ultra, QualityLevel.Custom };

    ProjectQualitySettings _saved;
    ProjectQualitySettings _edit;
    bool _syncing;
    bool _dirty;

    public QualitySettingsWindow()
    {
        InitializeComponent();

        _saved = ProjectQualitySettings.Current.Clone();
        _edit = _saved.Clone();

        foreach (var l in Levels) PresetCombo.Items.Add(l.ToString());
        foreach (var r in ShadowResolutions) ShadowResCombo.Items.Add(r.ToString(CultureInfo.InvariantCulture));
        for (int c = 1; c <= 4; c++) CascadesCombo.Items.Add(c.ToString(CultureInfo.InvariantCulture));

        PresetCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || PresetCombo.SelectedIndex < 0) return;
            _edit.ApplyPreset(Levels[PresetCombo.SelectedIndex]);
            Commit(refreshLevel: false);
        };
        ShadowsCheck.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            _edit.ShadowsEnabled = ShadowsCheck.IsChecked == true;
            Commit();
        };
        ShadowResCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || ShadowResCombo.SelectedIndex < 0) return;
            _edit.ShadowResolutionCap = ShadowResolutions[ShadowResCombo.SelectedIndex];
            Commit();
        };
        CascadesCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || CascadesCombo.SelectedIndex < 0) return;
            _edit.MaxCascades = CascadesCombo.SelectedIndex + 1;
            Commit();
        };
        RenderScaleSlider.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            _edit.RenderScale = (float)Math.Round(RenderScaleSlider.Value, 2);
            Commit();
        };
        VSyncCheck.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            _edit.VSync = VSyncCheck.IsChecked == true;
            Commit();
        };
        TargetFpsBox.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            _edit.TargetFrameRate = (int)Math.Round(TargetFpsBox.Value ?? 0m);
            Commit();
        };

        BtnRevert.Click += (_, _) =>
        {
            _edit = _saved.Clone();
            _dirty = false;
            ProjectQualitySettings.SetCurrent(_edit);
            SyncControls();
        };
        BtnSave.Click += (_, _) =>
        {
            if (ProjectService.Current == null)
            {
                Log.Warning("[Quality] Open a project before saving.");
                return;
            }
            if (ProjectRenderingSettings.SaveQuality(ProjectService.Current, _edit))
            {
                _saved = _edit.Clone();
                _dirty = false;
                Log.Success("[Quality] Saved ProjectSettings/rendering.json");
            }
            else
            {
                Log.Warning("[Quality] Could not write ProjectSettings/rendering.json");
            }
        };
        BtnClose.Click += (_, _) => Close();
        Closed += (_, _) =>
        {
            if (_dirty) ProjectQualitySettings.SetCurrent(_saved);
        };

        SyncControls();
    }

    void Commit(bool refreshLevel = true)
    {
        _edit.Normalize();
        if (refreshLevel) _edit.RefreshLevelFromValues();
        _dirty = true;
        ProjectQualitySettings.SetCurrent(_edit);
        SyncControls();
    }

    void SyncControls()
    {
        _syncing = true;
        try
        {
            PresetCombo.SelectedIndex = Array.IndexOf(Levels, _edit.Level);
            ShadowsCheck.IsChecked = _edit.ShadowsEnabled;
            ShadowResCombo.SelectedIndex = NearestResolutionIndex(_edit.ShadowResolutionCap);
            CascadesCombo.SelectedIndex = Math.Clamp(_edit.MaxCascades, 1, 4) - 1;
            RenderScaleSlider.Value = _edit.RenderScale;
            RenderScaleLabel.Text = _edit.RenderScale.ToString("0.00x", CultureInfo.InvariantCulture);
            VSyncCheck.IsChecked = _edit.VSync;
            TargetFpsBox.Value = _edit.TargetFrameRate;

            bool shadowsOn = _edit.ShadowsEnabled;
            ShadowResCombo.IsEnabled = shadowsOn;
            CascadesCombo.IsEnabled = shadowsOn;

            double tickMs = ProjectQualitySettings.FrameIntervalMs(_edit.VSync, _edit.TargetFrameRate, minIntervalMs: 4.0);
            InfoText.Text =
                $"Lights keep their own Shadow Resolution / Cascade Count; these values cap them. " +
                $"Play-view tick: {tickMs.ToString("0.0", CultureInfo.InvariantCulture)} ms " +
                $"(~{(1000.0 / tickMs).ToString("0", CultureInfo.InvariantCulture)} fps max). " +
                "The editor compositor is always display-synced, so VSync off cannot exceed the monitor refresh in practice.";
        }
        finally
        {
            _syncing = false;
        }
    }

    static int NearestResolutionIndex(int cap)
    {
        int best = 0;
        for (int i = 1; i < ShadowResolutions.Length; i++)
        {
            if (Math.Abs(ShadowResolutions[i] - cap) < Math.Abs(ShadowResolutions[best] - cap))
                best = i;
        }
        return best;
    }
}
