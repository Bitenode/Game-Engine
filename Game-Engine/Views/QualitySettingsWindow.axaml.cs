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
    static readonly QualityPlatform[] Platforms = { QualityPlatform.Desktop, QualityPlatform.Android, QualityPlatform.Xbox };
    static readonly int[] MsaaOptions = { 1, 2, 4, 8 };
    static readonly int[] MaxTextureOptions = { 0, 4096, 2048, 1024, 512, 256 };
    static readonly SsaoQuality[] SsaoOptions = { SsaoQuality.Off, SsaoQuality.Low, SsaoQuality.Medium, SsaoQuality.High };

    ProjectQualitySettings _saved;
    ProjectQualitySettings _edit;
    bool _syncing;
    bool _dirty;

    /// <summary>Platform whose tier is being edited, or null for the default (base) tier.</summary>
    QualityPlatform? _editPlatform;

    /// <summary>Settings the field controls show: the edited platform's tier, or the base when it has none.</summary>
    ProjectQualitySettings Tier => _editPlatform is { } p ? _edit.GetOverride(p) ?? _edit : _edit;

    bool TierEditable => _editPlatform is not { } p || _edit.GetOverride(p) != null;

    public QualitySettingsWindow()
    {
        InitializeComponent();

        _saved = ProjectQualitySettings.Authored.Clone();
        _edit = _saved.Clone();

        PlatformCombo.Items.Add("Default (all platforms)");
        foreach (var p in Platforms) PlatformCombo.Items.Add(p.ToString());
        foreach (var p in Platforms) PreviewCombo.Items.Add(p.ToString());
        foreach (var l in Levels) PresetCombo.Items.Add(l.ToString());
        foreach (var r in ShadowResolutions) ShadowResCombo.Items.Add(r.ToString(CultureInfo.InvariantCulture));
        for (int c = 1; c <= 4; c++) CascadesCombo.Items.Add(c.ToString(CultureInfo.InvariantCulture));
        foreach (var m in MsaaOptions) MsaaCombo.Items.Add(m == 1 ? "Off" : $"{m}x (forward path)");
        TaaModeCombo.Items.Add("Legacy");
        TaaModeCombo.Items.Add("Motion vectors");
        AoMethodCombo.Items.Add("SSAO (legacy)");
        AoMethodCombo.Items.Add("GTAO");
        SsrModeCombo.Items.Add("Legacy");
        SsrModeCombo.Items.Add("Hi-Z");
        UpscalerCombo.Items.Add("Bilinear");
        UpscalerCombo.Items.Add("FSR 1.0");
        MipLimitCombo.Items.Add("Full resolution");
        MipLimitCombo.Items.Add("Half");
        MipLimitCombo.Items.Add("Quarter");
        MipLimitCombo.Items.Add("Eighth");
        foreach (var t in MaxTextureOptions) MaxTextureCombo.Items.Add(t == 0 ? "No limit" : t.ToString(CultureInfo.InvariantCulture));
        foreach (var s in SsaoOptions) SsaoCombo.Items.Add(s.ToString());
        ColorSpaceCombo.Items.Add("Gamma (legacy)");
        ColorSpaceCombo.Items.Add("Linear");

        PlatformCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || PlatformCombo.SelectedIndex < 0) return;
            _editPlatform = PlatformCombo.SelectedIndex == 0 ? null : Platforms[PlatformCombo.SelectedIndex - 1];
            SyncControls();
        };
        OverrideCheck.IsCheckedChanged += (_, _) =>
        {
            if (_syncing || _editPlatform is not { } p) return;
            _edit.SetOverride(p, OverrideCheck.IsChecked == true ? ProjectQualitySettings.CreatePlatformDefaults(p, _edit) : null);
            Commit(refreshLevel: false);
        };
        PreviewCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || PreviewCombo.SelectedIndex < 0) return;
            ProjectQualitySettings.SetPreviewPlatform(Platforms[PreviewCombo.SelectedIndex]);
            SyncControls();
        };

        PresetCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || PresetCombo.SelectedIndex < 0) return;
            Tier.ApplyPreset(Levels[PresetCombo.SelectedIndex]);
            Commit(refreshLevel: false);
        };
        ShadowsCheck.IsCheckedChanged += (_, _) => Edit(t => t.ShadowsEnabled = ShadowsCheck.IsChecked == true);
        ShadowResCombo.SelectionChanged += (_, _) =>
        {
            if (ShadowResCombo.SelectedIndex >= 0) Edit(t => t.ShadowResolutionCap = ShadowResolutions[ShadowResCombo.SelectedIndex]);
        };
        CascadesCombo.SelectionChanged += (_, _) =>
        {
            if (CascadesCombo.SelectedIndex >= 0) Edit(t => t.MaxCascades = CascadesCombo.SelectedIndex + 1);
        };
        ShadowDistanceBox.ValueChanged += (_, _) => Edit(t => t.ShadowDistance = (float)(ShadowDistanceBox.Value ?? 0m));
        RenderScaleSlider.ValueChanged += (_, _) => Edit(t => t.RenderScale = (float)Math.Round(RenderScaleSlider.Value, 2));
        MsaaCombo.SelectionChanged += (_, _) =>
        {
            if (MsaaCombo.SelectedIndex >= 0) Edit(t => t.MsaaSamples = MsaaOptions[MsaaCombo.SelectedIndex]);
        };
        VSyncCheck.IsCheckedChanged += (_, _) => Edit(t => t.VSync = VSyncCheck.IsChecked == true);
        TargetFpsBox.ValueChanged += (_, _) => Edit(t => t.TargetFrameRate = (int)Math.Round(TargetFpsBox.Value ?? 0m));
        MipLimitCombo.SelectionChanged += (_, _) =>
        {
            if (MipLimitCombo.SelectedIndex >= 0) Edit(t => t.TextureMipLimit = MipLimitCombo.SelectedIndex);
        };
        MaxTextureCombo.SelectionChanged += (_, _) =>
        {
            if (MaxTextureCombo.SelectedIndex >= 0) Edit(t => t.MaxTextureSize = MaxTextureOptions[MaxTextureCombo.SelectedIndex]);
        };
        LodBiasBox.ValueChanged += (_, _) => Edit(t => t.LodBias = (float)(LodBiasBox.Value ?? 1m));
        LightsPerObjectBox.ValueChanged += (_, _) => Edit(t => t.MaxLightsPerObject = (int)Math.Round(LightsPerObjectBox.Value ?? 8m));
        SpotShadowsBox.ValueChanged += (_, _) => Edit(t => t.MaxShadowedSpotLights = (int)Math.Round(SpotShadowsBox.Value ?? -1m));
        PointShadowsBox.ValueChanged += (_, _) => Edit(t => t.MaxShadowedPointLights = (int)Math.Round(PointShadowsBox.Value ?? -1m));
        PostCheck.IsCheckedChanged += (_, _) => Edit(t => t.AllowPostProcessing = PostCheck.IsChecked == true);
        SsaoCombo.SelectionChanged += (_, _) =>
        {
            if (SsaoCombo.SelectedIndex >= 0) Edit(t => t.Ssao = SsaoOptions[SsaoCombo.SelectedIndex]);
        };
        SsrCheck.IsCheckedChanged += (_, _) => Edit(t => t.AllowSsr = SsrCheck.IsChecked == true);
        BloomCheck.IsCheckedChanged += (_, _) => Edit(t => t.AllowBloom = BloomCheck.IsChecked == true);
        TaaCheck.IsCheckedChanged += (_, _) => Edit(t => t.AllowTaa = TaaCheck.IsChecked == true);
        VolFogCheck.IsCheckedChanged += (_, _) => Edit(t => t.AllowVolumetricFog = VolFogCheck.IsChecked == true);
        MotionBlurCheck.IsCheckedChanged += (_, _) => Edit(t => t.AllowMotionBlur = MotionBlurCheck.IsChecked == true);
        SunShaftsCheck.IsCheckedChanged += (_, _) => Edit(t => t.AllowSunShafts = SunShaftsCheck.IsChecked == true);
        DefaultPostCheck.IsCheckedChanged += (_, _) => Edit(t => t.DefaultPostEffects = DefaultPostCheck.IsChecked == true);
        VolFogStepsBox.ValueChanged += (_, _) => Edit(t => t.VolumetricFogMaxSteps = (int)Math.Round(VolFogStepsBox.Value ?? 0m));
        TaaModeCombo.SelectionChanged += (_, _) =>
        {
            if (TaaModeCombo.SelectedIndex >= 0) Edit(t => t.TemporalAA = TaaModeCombo.SelectedIndex == 1 ? TaaMode.MotionVectors : TaaMode.Legacy);
        };
        TaaForwardCheck.IsCheckedChanged += (_, _) => Edit(t => t.TaaForwardPath = TaaForwardCheck.IsChecked == true);
        TaaPlanetsCheck.IsCheckedChanged += (_, _) => Edit(t => t.TaaOnPlanets = TaaPlanetsCheck.IsChecked == true);
        MvOverlaysCheck.IsCheckedChanged += (_, _) => Edit(t => t.MotionVectorOverlays = MvOverlaysCheck.IsChecked == true);
        AoMethodCombo.SelectionChanged += (_, _) =>
        {
            if (AoMethodCombo.SelectedIndex >= 0)
                Edit(t => t.AoMethod = AoMethodCombo.SelectedIndex == 1 ? AmbientOcclusionMethod.Gtao : AmbientOcclusionMethod.Ssao);
        };
        SsrModeCombo.SelectionChanged += (_, _) =>
        {
            if (SsrModeCombo.SelectedIndex >= 0) Edit(t => t.SsrMode = SsrModeCombo.SelectedIndex == 1 ? SsrMode.HiZ : SsrMode.Legacy);
        };
        UpscalerCombo.SelectionChanged += (_, _) =>
        {
            if (UpscalerCombo.SelectedIndex >= 0)
                Edit(t => t.Upscaler = UpscalerCombo.SelectedIndex == 1 ? UpscaleFilter.Fsr1 : UpscaleFilter.Bilinear);
        };
        FsrSharpnessBox.ValueChanged += (_, _) => Edit(t => t.FsrSharpness = (float)(FsrSharpnessBox.Value ?? 0.8m));
        DynResCheck.IsCheckedChanged += (_, _) => Edit(t => t.DynamicResolution = DynResCheck.IsChecked == true);
        DynResMinBox.ValueChanged += (_, _) => Edit(t => t.DynamicResolutionMinScale = (float)(DynResMinBox.Value ?? 0.6m));
        DynResMaxBox.ValueChanged += (_, _) => Edit(t => t.DynamicResolutionMaxScale = (float)(DynResMaxBox.Value ?? 1m));
        DynResMsBox.ValueChanged += (_, _) => Edit(t => t.DynamicResolutionTargetMs = (float)(DynResMsBox.Value ?? 0m));
        ClusteredCheck.IsCheckedChanged += (_, _) => Edit(t => t.ClusteredLighting = ClusteredCheck.IsChecked == true);
        MaxVisibleLightsBox.ValueChanged += (_, _) => Edit(t => t.MaxVisibleLights = (int)Math.Round(MaxVisibleLightsBox.Value ?? 512m));
        MaxLightsPerClusterBox.ValueChanged += (_, _) => Edit(t => t.MaxLightsPerCluster = (int)Math.Round(MaxLightsPerClusterBox.Value ?? 32m));
        FogLocalLightsBox.ValueChanged += (_, _) => Edit(t => t.VolumetricFogLocalLights = (int)Math.Round(FogLocalLightsBox.Value ?? 0m));
        DynShadowResCheck.IsCheckedChanged += (_, _) => Edit(t => t.DynamicShadowResolution = DynShadowResCheck.IsChecked == true);
        CacheShadowsCheck.IsCheckedChanged += (_, _) => Edit(t => t.CacheStaticShadows = CacheShadowsCheck.IsChecked == true);
        GBufferDecalsCheck.IsCheckedChanged += (_, _) => Edit(t => t.GBufferDecals = GBufferDecalsCheck.IsChecked == true);
        ColorSpaceCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || ColorSpaceCombo.SelectedIndex < 0) return;
            _edit.ColorSpace = ColorSpaceCombo.SelectedIndex == 1 ? RenderColorSpace.Linear : RenderColorSpace.Gamma;
            Commit(refreshLevel: false);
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

    void Edit(Action<ProjectQualitySettings> apply)
    {
        if (_syncing || !TierEditable) return;
        apply(Tier);
        Commit();
    }

    void Commit(bool refreshLevel = true)
    {
        _edit.Normalize();
        if (refreshLevel) Tier.RefreshLevelFromValues();
        _dirty = true;
        ProjectQualitySettings.SetCurrent(_edit);
        SyncControls();
    }

    void SyncControls()
    {
        _syncing = true;
        try
        {
            var t = Tier;
            bool editable = TierEditable;

            PlatformCombo.SelectedIndex = _editPlatform is { } ep ? Array.IndexOf(Platforms, ep) + 1 : 0;
            OverrideCheck.IsEnabled = _editPlatform != null;
            OverrideCheck.IsChecked = _editPlatform is { } op && _edit.GetOverride(op) != null;
            PreviewCombo.SelectedIndex = Array.IndexOf(Platforms, ProjectQualitySettings.ActivePlatform);

            PresetCombo.SelectedIndex = Array.IndexOf(Levels, t.Level);
            ShadowsCheck.IsChecked = t.ShadowsEnabled;
            ShadowResCombo.SelectedIndex = NearestIndex(ShadowResolutions, t.ShadowResolutionCap);
            CascadesCombo.SelectedIndex = Math.Clamp(t.MaxCascades, 1, 4) - 1;
            ShadowDistanceBox.Value = (decimal)Math.Round(t.ShadowDistance);
            RenderScaleSlider.Value = t.RenderScale;
            RenderScaleLabel.Text = t.RenderScale.ToString("0.00x", CultureInfo.InvariantCulture);
            MsaaCombo.SelectedIndex = Math.Max(0, Array.IndexOf(MsaaOptions, t.MsaaSamples));
            VSyncCheck.IsChecked = t.VSync;
            TargetFpsBox.Value = t.TargetFrameRate;
            MipLimitCombo.SelectedIndex = Math.Clamp(t.TextureMipLimit, 0, MipLimitCombo.ItemCount - 1);
            MaxTextureCombo.SelectedIndex = t.MaxTextureSize <= 0 ? 0 : NearestIndex(MaxTextureOptions, t.MaxTextureSize, skipFirst: true);
            LodBiasBox.Value = (decimal)Math.Round(t.LodBias, 2);
            LightsPerObjectBox.Value = t.MaxLightsPerObject;
            SpotShadowsBox.Value = t.MaxShadowedSpotLights;
            PointShadowsBox.Value = t.MaxShadowedPointLights;
            PostCheck.IsChecked = t.AllowPostProcessing;
            SsaoCombo.SelectedIndex = Math.Max(0, Array.IndexOf(SsaoOptions, t.Ssao));
            SsrCheck.IsChecked = t.AllowSsr;
            BloomCheck.IsChecked = t.AllowBloom;
            TaaCheck.IsChecked = t.AllowTaa;
            VolFogCheck.IsChecked = t.AllowVolumetricFog;
            VolFogStepsBox.Value = t.VolumetricFogMaxSteps;
            MotionBlurCheck.IsChecked = t.AllowMotionBlur;
            SunShaftsCheck.IsChecked = t.AllowSunShafts;
            DefaultPostCheck.IsChecked = t.DefaultPostEffects;
            TaaModeCombo.SelectedIndex = t.TemporalAA == TaaMode.MotionVectors ? 1 : 0;
            TaaForwardCheck.IsChecked = t.TaaForwardPath;
            TaaPlanetsCheck.IsChecked = t.TaaOnPlanets;
            MvOverlaysCheck.IsChecked = t.MotionVectorOverlays;
            AoMethodCombo.SelectedIndex = t.AoMethod == AmbientOcclusionMethod.Gtao ? 1 : 0;
            SsrModeCombo.SelectedIndex = t.SsrMode == SsrMode.HiZ ? 1 : 0;
            UpscalerCombo.SelectedIndex = t.Upscaler == UpscaleFilter.Fsr1 ? 1 : 0;
            FsrSharpnessBox.Value = (decimal)Math.Round(t.FsrSharpness, 2);
            DynResCheck.IsChecked = t.DynamicResolution;
            DynResMinBox.Value = (decimal)Math.Round(t.DynamicResolutionMinScale, 2);
            DynResMaxBox.Value = (decimal)Math.Round(t.DynamicResolutionMaxScale, 2);
            DynResMsBox.Value = (decimal)Math.Round(t.DynamicResolutionTargetMs, 1);
            ClusteredCheck.IsChecked = t.ClusteredLighting;
            MaxVisibleLightsBox.Value = t.MaxVisibleLights;
            MaxLightsPerClusterBox.Value = t.MaxLightsPerCluster;
            FogLocalLightsBox.Value = t.VolumetricFogLocalLights;
            DynShadowResCheck.IsChecked = t.DynamicShadowResolution;
            CacheShadowsCheck.IsChecked = t.CacheStaticShadows;
            GBufferDecalsCheck.IsChecked = t.GBufferDecals;
            ColorSpaceCombo.SelectedIndex = _edit.ColorSpace == RenderColorSpace.Linear ? 1 : 0;

            bool shadowsOn = t.ShadowsEnabled;
            bool postOn = t.AllowPostProcessing;
            foreach (Control c in new Control[]
                     {
                         PresetCombo, ShadowsCheck, ShadowDistanceBox, RenderScaleSlider, MsaaCombo, VSyncCheck, TargetFpsBox,
                         MipLimitCombo, MaxTextureCombo, LodBiasBox, LightsPerObjectBox, PostCheck,
                     })
                c.IsEnabled = editable;
            ShadowResCombo.IsEnabled = editable && shadowsOn;
            CascadesCombo.IsEnabled = editable && shadowsOn;
            SpotShadowsBox.IsEnabled = editable && shadowsOn;
            PointShadowsBox.IsEnabled = editable && shadowsOn;
            foreach (Control c in new Control[] { SsaoCombo, SsrCheck, BloomCheck, TaaCheck, VolFogCheck, MotionBlurCheck, SunShaftsCheck, DefaultPostCheck })
                c.IsEnabled = editable && postOn;
            VolFogStepsBox.IsEnabled = editable && postOn && t.AllowVolumetricFog;
            foreach (Control c in new Control[]
                     {
                         TaaModeCombo, AoMethodCombo, SsrModeCombo, UpscalerCombo, DynResCheck, ClusteredCheck,
                         DynShadowResCheck, CacheShadowsCheck, GBufferDecalsCheck,
                     })
                c.IsEnabled = editable;
            bool mvTaa = t.TemporalAA == TaaMode.MotionVectors;
            TaaForwardCheck.IsEnabled = editable && mvTaa;
            TaaPlanetsCheck.IsEnabled = editable && mvTaa;
            MvOverlaysCheck.IsEnabled = editable && mvTaa;
            FsrSharpnessBox.IsEnabled = editable && t.Upscaler == UpscaleFilter.Fsr1;
            DynResMinBox.IsEnabled = editable && t.DynamicResolution;
            DynResMaxBox.IsEnabled = editable && t.DynamicResolution;
            DynResMsBox.IsEnabled = editable && t.DynamicResolution;
            MaxVisibleLightsBox.IsEnabled = editable && t.ClusteredLighting;
            MaxLightsPerClusterBox.IsEnabled = editable && t.ClusteredLighting;
            FogLocalLightsBox.IsEnabled = editable && t.ClusteredLighting && postOn && t.AllowVolumetricFog;
            ColorSpaceCombo.IsEnabled = _editPlatform == null;

            double tickMs = ProjectQualitySettings.FrameIntervalMs(t.VSync, t.TargetFrameRate, minIntervalMs: 4.0);
            string tierNote = _editPlatform is { } np
                ? editable
                    ? $"Editing the {np} tier. Settings saved here only apply on {np}. "
                    : $"{np} uses the Default tier (shown read-only). Tick \"Use a separate tier\" to give {np} its own values, seeded with recommended {np} defaults. "
                : "Editing the Default tier, used by every platform without its own tier. ";
            InfoText.Text =
                tierNote +
                $"Game View previews the {ProjectQualitySettings.ActivePlatform} tier. " +
                "Lights keep their own Shadow Resolution / Cascade Count; these values cap them. Post-processing volumes keep " +
                "their settings; the tier only turns effects off or caps their cost. " +
                PostEffectsStatus.Describe() + " " +
                $"Play-view tick: {tickMs.ToString("0.0", CultureInfo.InvariantCulture)} ms " +
                $"(~{(1000.0 / tickMs).ToString("0", CultureInfo.InvariantCulture)} fps max). " +
                "The editor compositor is always display-synced, so VSync off cannot exceed the monitor refresh in practice. " +
                "Color space is project-wide and not part of the presets: Linear decodes color textures and colors to linear light, " +
                "lights in linear and encodes to sRGB on present. Gamma keeps the legacy look.";
        }
        finally
        {
            _syncing = false;
        }
    }

    static int NearestIndex(int[] values, int target, bool skipFirst = false)
    {
        int best = skipFirst ? 1 : 0;
        for (int i = best + 1; i < values.Length; i++)
        {
            if (Math.Abs(values[i] - target) < Math.Abs(values[best] - target))
                best = i;
        }
        return best;
    }
}
