#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;
using Grid = Avalonia.Controls.Grid;
using Path = System.IO.Path;
using SN = System.Numerics;

namespace Game_Engine.Views;

/// <summary>
/// Interactive Solar System Creator panel: visual 2D orbital orrery, preset system generator,
/// full planet/moon/star/asteroid-belt editor, biome map creation &amp; assignment, and
/// scene-object surface placement.
/// </summary>
public partial class SolarSystemCreatorPanel : UserControl
{
    enum InspectorViewMode { Auto, SceneSetup }

    SolarSystemBuilder.SolarSystemSnapshot _snap = new();
    GameObject? _selected;
    GameObject? _inspectedTarget;
    InspectorViewMode _inspectedMode = InspectorViewMode.Auto;
    int _inspectedBehaviorCount = -1;
    long _lastSceneGeneration = -1;
    InspectorViewMode _viewMode = InspectorViewMode.Auto;
    bool _suppressSceneRefresh;
    bool _refreshQueued;
    bool _pendingSceneFit = true;
    readonly Random _rng = new();

    // Debounced live rebuild timers so slider drags stay smooth and commit cleanly
    readonly DispatcherTimer _planetRebuildTimer;
    PlanetTerrain? _pendingRebuildPlanet;
    readonly DispatcherTimer _beltRespawnTimer;
    AsteroidField? _pendingRespawnBelt;

    // Live-synced transform field boxes for the currently selected body
    Action? _syncPositionFields;

    // Per-panel state for the "Place Scene Object on Surface" card
    string _placeName = "Outpost";
    string _placePrimitive = "Cube";
    string _placeAssetPath = "";
    float _placeLat = 18f;
    float _placeLon = 12f;
    float _placeLift = 0.5f;

    public SolarSystemCreatorPanel()
    {
        InitializeComponent();

        _planetRebuildTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _planetRebuildTimer.Tick += (_, _) =>
        {
            _planetRebuildTimer.Stop();
            var target = _pendingRebuildPlanet;
            _pendingRebuildPlanet = null;
            if (target?.gameObject != null)
            {
                _suppressSceneRefresh = true;
                try { target.RebuildFromSettings(); }
                finally { _suppressSceneRefresh = false; }
                UpdateStatus($"Updated planet '{target.gameObject.Name}' (R={target.Radius:0}m, Seed={target.Seed}).");
            }
        };

        _beltRespawnTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _beltRespawnTimer.Tick += (_, _) =>
        {
            _beltRespawnTimer.Stop();
            var target = _pendingRespawnBelt;
            _pendingRespawnBelt = null;
            if (target?.gameObject != null)
            {
                _suppressSceneRefresh = true;
                try { target.Respawn(); }
                finally { _suppressSceneRefresh = false; }
                SceneService.RequestFrame();
                UpdateStatus($"Respawned asteroid belt '{target.gameObject.Name}' ({target.Count} rocks).");
            }
        };

        CmbSystemPreset.ItemsSource = new[]
        {
            "Earth & Moon",
            "Binary Horizon",
            "Alien Nebula",
            "Inner System (4 Worlds)"
        };
        CmbSystemPreset.SelectedIndex = 0;

        CmbNewArchetype.ItemsSource = new[]
        {
            "Temperate Ocean",
            "Desert World",
            "Frozen Tundra",
            "Volcanic World",
            "Alien Violet",
            "Ringed Giant",
            "Rocky Moon"
        };
        CmbNewArchetype.SelectedIndex = 0;

        BtnGenerateSystem.Click += (_, _) => OnGenerateSystem();
        BtnAddPlanet.Click += (_, _) => OnAddPlanet();
        BtnAddMoon.Click += (_, _) => OnAddMoon();
        BtnAddStar.Click += (_, _) => OnAddStar();
        BtnAddBelt.Click += (_, _) => OnAddBelt();
        BtnEnsurePlayable.Click += (_, _) => OnEnsurePlayable();
        BtnAddShip.Click += (_, _) => OnAddShip();
        BtnRefresh.Click += (_, _) => RefreshAll(fitMap: false);
        BtnViewIso.Click += (_, _) => MapCanvas.SetViewIso();
        BtnViewTop.Click += (_, _) => MapCanvas.SetViewTop();
        BtnViewSide.Click += (_, _) => MapCanvas.SetViewSide();
        BtnFitMap.Click += (_, _) => MapCanvas.FitAll();
        BtnFixOverlaps.Click += (_, _) =>
        {
            _suppressSceneRefresh = true;
            int moved;
            try { moved = SolarSystemBuilder.ResolveAllOverlaps(minGap: 600f); }
            finally { _suppressSceneRefresh = false; }
            RefreshAll(fitMap: true);
            UpdateStatus(moved > 0
                ? $"Resolved 3D overlaps (adjusted {moved} body clearance step(s))."
                : "No overlapping planets, rings, or belts detected in 3D space.");
        };
        BtnFrameSelected.Click += (_, _) => FrameSelectedInScene();
        BtnSceneSetup.Click += (_, _) =>
        {
            _viewMode = InspectorViewMode.SceneSetup;
            RebuildInspector();
        };

        MapCanvas.BodySelected += go =>
        {
            _selected = go;
            _viewMode = InspectorViewMode.Auto;
            if (go != null) SelectionService.Set(go);
            RebuildOutliner();
            RebuildInspector();
            UpdateStatus(go != null ? $"Selected '{go.Name}'." : "Ready.");
        };

        MapCanvas.BodyMoved += go =>
        {
            _suppressSceneRefresh = true;
            try
            {
                SceneService.NotifyChanged();
                SceneService.RequestFrame();
            }
            finally { _suppressSceneRefresh = false; }
            if (ReferenceEquals(go, _selected))
                _syncPositionFields?.Invoke();
            var wp = SceneGraphUtil.AccumulateWorld(go).Translation;
            UpdateStatus($"Moved '{go.Name}' to ({wp.X:0}, {wp.Y:0}, {wp.Z:0}).");
        };

        MapCanvas.BodyDoubleClicked += go =>
        {
            SelectionService.Set(go);
            SelectionService.RequestFrame(go);
            UpdateStatus($"Framed '{go.Name}' in Scene View.");
        };

        AttachedToVisualTree += (_, _) =>
        {
            SceneService.Changed -= OnSceneChanged;
            SceneService.Changed += OnSceneChanged;
            SceneService.SceneReplaced -= OnSceneReplaced;
            SceneService.SceneReplaced += OnSceneReplaced;
            RefreshAll(fitMap: _pendingSceneFit, forceInspectorRebuild: true);
        };

        DetachedFromVisualTree += (_, _) =>
        {
            SceneService.Changed -= OnSceneChanged;
            SceneService.SceneReplaced -= OnSceneReplaced;
            _planetRebuildTimer.Stop();
            _beltRespawnTimer.Stop();
        };
    }

    void OnSceneReplaced()
    {
        _selected = null;
        _inspectedTarget = null;
        _inspectedBehaviorCount = -1;
        _pendingSceneFit = true;
        QueueSceneRefresh();
    }

    void OnSceneChanged()
    {
        if (_suppressSceneRefresh) return;
        QueueSceneRefresh();
    }

    void QueueSceneRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (VisualRoot == null) return;
            RefreshAll(fitMap: false, forceInspectorRebuild: false);
        }, DispatcherPriority.Background);
    }

    void RefreshAll(bool fitMap, bool forceInspectorRebuild = true)
    {
        long gen = SceneService.SceneGeneration;
        bool sceneChanged = gen != _lastSceneGeneration;
        _lastSceneGeneration = gen;
        if (sceneChanged)
        {
            _selected = null;
            _inspectedTarget = null;
            _inspectedBehaviorCount = -1;
            _pendingSceneFit = true;
        }

        _snap = SolarSystemBuilder.ScanScene();

        // Keep selection valid if it's still in the scene
        if (_selected != null && !IsInSnapshot(_selected))
            _selected = null;
        if (_selected == null)
        {
            _selected = _snap.Planets.FirstOrDefault()
                ?? _snap.Stars.FirstOrDefault()
                ?? _snap.AsteroidBelts.FirstOrDefault();
        }

        int moons = _snap.Planets.Count(p => p.Parent != null && p.Parent.Behaviors.Any(b => b is PlanetTerrain));
        int primaries = _snap.Planets.Count - moons;
        TxtSystemStats.Text = $"{_snap.Stars.Count} Star{Plural(_snap.Stars.Count)} · {primaries} Planet{Plural(primaries)}"
            + (moons > 0 ? $" · {moons} Moon{Plural(moons)}" : "")
            + $" · {_snap.AsteroidBelts.Count} Belt{Plural(_snap.AsteroidBelts.Count)}";

        MapCanvas.SetData(_snap, _selected);
        bool hasAnyBodies = _snap.Planets.Count > 0 || _snap.Stars.Count > 0 || _snap.AsteroidBelts.Count > 0;
        if (fitMap || (_pendingSceneFit && hasAnyBodies))
        {
            if (hasAnyBodies) _pendingSceneFit = false;
            Dispatcher.UIThread.Post(() => MapCanvas.FitAll(), DispatcherPriority.Loaded);
        }

        RebuildOutliner();

        // Only rebuild InspectorStack when explicitly requested, the scene was replaced,
        // the selected target/mode/components changed, or it's empty — never wipe active
        // TextBox/ComboBox/Slider controls on background SceneService.Changed bursts!
        int curBehaviorCount = _selected?.Behaviors.Count ?? -1;
        bool targetChanged = !ReferenceEquals(_selected, _inspectedTarget)
            || _viewMode != _inspectedMode
            || curBehaviorCount != _inspectedBehaviorCount
            || InspectorStack.Children.Count == 0;

        bool userEditing = InspectorStack.IsKeyboardFocusWithin;
        if (forceInspectorRebuild || sceneChanged || (targetChanged && !userEditing))
        {
            RebuildInspector();
        }
        else if (!userEditing)
        {
            _syncPositionFields?.Invoke();
        }
    }

    bool IsInSnapshot(GameObject go)
        => _snap.Planets.Contains(go) || _snap.Stars.Contains(go) || _snap.AsteroidBelts.Contains(go)
           || ReferenceEquals(go, _snap.SkyboxObject) || _snap.Cameras.Contains(go);

    static string Plural(int n) => n == 1 ? "" : "s";

    void UpdateStatus(string msg) => TxtStatus.Text = msg;

    PlanetArchetype SelectedArchetype() => CmbNewArchetype.SelectedIndex switch
    {
        1 => PlanetArchetype.DesertWorld,
        2 => PlanetArchetype.FrozenTundra,
        3 => PlanetArchetype.VolcanicWorld,
        4 => PlanetArchetype.AlienViolet,
        5 => PlanetArchetype.RingedGiant,
        6 => PlanetArchetype.RockyMoon,
        _ => PlanetArchetype.TemperateOcean
    };

    SolarSystemPreset SelectedPreset() => CmbSystemPreset.SelectedIndex switch
    {
        1 => SolarSystemPreset.BinaryHorizon,
        2 => SolarSystemPreset.AlienNebula,
        3 => SolarSystemPreset.InnerSystemFourWorlds,
        _ => SolarSystemPreset.EarthAndMoon
    };

    // ───────────────────────────── Top Bar Actions ─────────────────────────────

    void OnGenerateSystem()
    {
        var preset = SelectedPreset();
        bool replace = ChkReplaceOnGenerate.IsChecked == true;
        var graphs = SolarSystemBuilder.DiscoverProjectBiomeGraphs();
        string? starterGraph = graphs.FirstOrDefault(g => g.EndsWith("PlanetBiomes.biomegraph", StringComparison.OrdinalIgnoreCase))
            ?? graphs.FirstOrDefault();

        _suppressSceneRefresh = true;
        List<GameObject> created;
        try
        {
            created = SolarSystemBuilder.GeneratePresetSystem(preset, replace, starterGraph, attachOrbits: ChkAttachOrbits.IsChecked == true);
        }
        finally { _suppressSceneRefresh = false; }

        _selected = created.FirstOrDefault(g => g.Behaviors.Any(b => b is PlanetTerrain)) ?? created.FirstOrDefault();
        _viewMode = InspectorViewMode.Auto;
        if (_selected != null) SelectionService.Set(_selected);
        RefreshAll(fitMap: true);
        UpdateStatus($"Generated '{CmbSystemPreset.SelectedItem}' solar system ({created.Count} objects).");
    }

    void OnAddPlanet()
    {
        var arch = SelectedArchetype();
        float radius = arch switch
        {
            PlanetArchetype.RingedGiant => 1600f,
            PlanetArchetype.RockyMoon => 320f,
            _ => 1000f
        };
        var pos = SolarSystemBuilder.SuggestNextOrbitPosition(radius, _snap);
        int idx = _snap.Planets.Count + 1;
        var graphs = SolarSystemBuilder.DiscoverProjectBiomeGraphs();
        string defaultGraph = graphs.FirstOrDefault(g => g.EndsWith("PlanetBiomes.biomegraph", StringComparison.OrdinalIgnoreCase))
            ?? graphs.FirstOrDefault() ?? "";

        _suppressSceneRefresh = true;
        GameObject planet;
        try
        {
            planet = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
            {
                Name = $"Planet {idx}",
                Archetype = arch,
                Radius = radius,
                Seed = _rng.Next(1, 99999),
                WorldPosition = pos,
                BiomeGraphPath = arch == PlanetArchetype.RockyMoon ? "" : defaultGraph,
                AddAtmosphere = arch != PlanetArchetype.RockyMoon,
                AddWeather = arch is PlanetArchetype.TemperateOcean or PlanetArchetype.FrozenTundra or PlanetArchetype.AlienViolet,
                AddVegetation = arch is PlanetArchetype.TemperateOcean or PlanetArchetype.AlienViolet,
                EnableRings = arch == PlanetArchetype.RingedGiant,
                EnableAurora = arch is PlanetArchetype.AlienViolet or PlanetArchetype.FrozenTundra,
                EnableWater = arch is PlanetArchetype.TemperateOcean or PlanetArchetype.AlienViolet or PlanetArchetype.VolcanicWorld,
                AddPlayerSpawner = _snap.Planets.Count == 0
            });
            if (ChkAttachOrbits.IsChecked == true) SolarSystemBuilder.AttachDefaultOrbit(planet);
        }
        finally { _suppressSceneRefresh = false; }

        _selected = planet;
        _viewMode = InspectorViewMode.Auto;
        SelectionService.Set(planet);
        RefreshAll(fitMap: true);
        UpdateStatus($"Created planet '{planet.Name}' ({arch}, R={radius:0}m).");
    }

    void OnAddMoon()
    {
        var host = (_selected != null && _selected.Behaviors.Any(b => b is PlanetTerrain))
            ? _selected
            : _snap.Planets.FirstOrDefault();
        if (host == null)
        {
            UpdateStatus("Add a planet first before adding a moon.");
            return;
        }
        var hostPt = host.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
        float moonR = MathF.Round(Math.Clamp((hostPt?.Radius ?? 1000f) * 0.26f, 120f, 650f));
        var moonPos = SolarSystemBuilder.SuggestMoonPosition(host, moonR);
        int moonNum = host.Children.Count(c => c.Behaviors.Any(b => b is PlanetTerrain)) + 1;

        _suppressSceneRefresh = true;
        GameObject moon;
        try
        {
            moon = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
            {
                Name = $"{host.Name} Moon {moonNum}",
                Archetype = PlanetArchetype.RockyMoon,
                Radius = moonR,
                Seed = _rng.Next(1, 99999),
                WorldPosition = moonPos,
                AddAtmosphere = false,
                AddWeather = false,
                AddVegetation = false,
                EnableWater = false,
                Parent = host
            });
            if (ChkAttachOrbits.IsChecked == true) SolarSystemBuilder.AttachDefaultOrbit(moon);
        }
        finally { _suppressSceneRefresh = false; }

        _selected = moon;
        _viewMode = InspectorViewMode.Auto;
        SelectionService.Set(moon);
        RefreshAll(fitMap: true);
        UpdateStatus($"Created moon '{moon.Name}' orbiting '{host.Name}'.");
    }

    void OnAddStar()
    {
        int idx = _snap.Stars.Count + 1;
        bool first = _snap.Stars.Count == 0;
        var pos = first
            ? new SN.Vector3(-8000f, 3600f, -6000f)
            : new SN.Vector3(-6000f + idx * 2400f, 2800f, -8500f);

        _suppressSceneRefresh = true;
        GameObject star;
        try
        {
            star = SolarSystemBuilder.CreateStar(
                name: first ? "Sun" : $"Star {idx}",
                position: pos,
                lightType: first ? LightType.Directional : LightType.Point,
                intensity: first ? 1.15f : 0.9f,
                kelvin: first ? 5800f : 8500f,
                castShadows: first);
        }
        finally { _suppressSceneRefresh = false; }

        _selected = star;
        _viewMode = InspectorViewMode.Auto;
        SelectionService.Set(star);
        RefreshAll(fitMap: true);
        UpdateStatus($"Created star '{star.Name}'.");
    }

    void OnAddBelt()
    {
        var pos = SolarSystemBuilder.SuggestNextOrbitPosition(500f, _snap);
        int idx = _snap.AsteroidBelts.Count + 1;

        _suppressSceneRefresh = true;
        GameObject belt;
        try
        {
            belt = SolarSystemBuilder.CreateAsteroidBelt(
                name: $"Asteroid Belt {idx}",
                position: pos,
                count: 64,
                fieldRadius: 550f,
                minRadius: 1.5f,
                maxRadius: 20f,
                seed: _rng.Next(1, 99999));
        }
        finally { _suppressSceneRefresh = false; }

        _selected = belt;
        _viewMode = InspectorViewMode.Auto;
        SelectionService.Set(belt);
        RefreshAll(fitMap: true);
        UpdateStatus($"Created asteroid belt '{belt.Name}'.");
    }

    void OnAddShip()
    {
        var near = _selected != null && _selected.GetComponent<PlanetPlayerSpawner>() != null ? _selected : null;
        _suppressSceneRefresh = true;
        GameObject ship;
        try { ship = SolarSystemBuilder.CreateSpacecraft(near); }
        finally { _suppressSceneRefresh = false; }

        SelectionService.Set(ship);
        RefreshAll(fitMap: false);
        UpdateStatus("Added a spacecraft. In Play press E to board; W/S thrust, Space up, Ctrl down, mouse steer, Shift boost, X brake.");
    }

    void OnEnsurePlayable()
    {
        _suppressSceneRefresh = true;
        int added;
        try { added = SolarSystemBuilder.EnsurePlayableSystem(); }
        finally { _suppressSceneRefresh = false; }

        RefreshAll(fitMap: false);
        UpdateStatus(added > 0
            ? $"Added {added} missing scene setup item(s) (Skybox / Sun / Camera / Spawner)."
            : "System already has Space Skybox, Sun, Main Camera, and Player Spawner.");
    }

    void FrameSelectedInScene()
    {
        if (_selected == null)
        {
            UpdateStatus("Select a planet, star, or belt first.");
            return;
        }
        SelectionService.Set(_selected);
        SelectionService.RequestFrame(_selected);
        UpdateStatus($"Framed '{_selected.Name}' in Scene View.");
    }

    void DeleteBody(GameObject go)
    {
        string name = go.Name;
        _suppressSceneRefresh = true;
        try
        {
            if (go.Parent != null) go.RemoveFromParent();
            else SceneService.Remove(go);
            if (ReferenceEquals(_selected, go)) _selected = null;
            SceneService.NotifyChanged();
        }
        finally { _suppressSceneRefresh = false; }

        RefreshAll(fitMap: false);
        UpdateStatus($"Removed '{name}' from scene.");
    }

    // ───────────────────────────── Left Outliner ─────────────────────────────

    void RebuildOutliner()
    {
        OutlinerPanel.Children.Clear();

        AddOutlinerHeader("STARS");
        if (_snap.Stars.Count == 0)
            AddOutlinerHint("No stars yet — click + Star");
        else
            foreach (var s in _snap.Stars)
            {
                var l = s.Behaviors.OfType<Light>().FirstOrDefault();
                Color col = l != null
                    ? (l.UseColorTemperature ? SolarSystemBuilder.KelvinToPreviewColor(l.ColorTemperature) : l.Color)
                    : Color.Parse("#FFE08A");
                AddOutlinerItem(s, col, l != null ? $"{l.Type} · {l.Intensity:0.#}" : "Light", indent: 0);
            }

        AddOutlinerHeader("PLANETS & MOONS");
        if (_snap.Planets.Count == 0)
            AddOutlinerHint("No planets yet — click + Planet");
        else
        {
            // Show primary planets with their child moons indented underneath
            var primaries = _snap.Planets.Where(p => p.Parent == null || !p.Parent.Behaviors.Any(b => b is PlanetTerrain)).ToList();
            var shown = new HashSet<GameObject>();
            foreach (var p in primaries)
            {
                AddPlanetOutlinerRecursive(p, 0, shown);
            }
            foreach (var p in _snap.Planets)
                if (!shown.Contains(p))
                    AddPlanetOutlinerRecursive(p, 0, shown);
        }

        AddOutlinerHeader("ASTEROID BELTS");
        if (_snap.AsteroidBelts.Count == 0)
            AddOutlinerHint("None — click + Asteroid Belt");
        else
            foreach (var b in _snap.AsteroidBelts)
            {
                var af = b.Behaviors.OfType<AsteroidField>().FirstOrDefault();
                AddOutlinerItem(b, Color.Parse("#C4B49A"), $"{af?.Count ?? 0} rocks · R {af?.FieldRadius ?? 0:0}m", indent: 0);
            }

        AddOutlinerHeader("SCENE ENVIRONMENT");
        var envBtn = new Button
        {
            Classes = { "ss-outliner-item" },
            Background = _viewMode == InspectorViewMode.SceneSetup
                ? new SolidColorBrush(Color.Parse("#1F345C"))
                : Brushes.Transparent,
            BorderBrush = _viewMode == InspectorViewMode.SceneSetup
                ? new SolidColorBrush(Color.Parse("#4D90FF"))
                : Brushes.Transparent,
            Content = new StackPanel
            {
                Spacing = 1,
                Children =
                {
                    new TextBlock { Text = "Skybox & Main Camera", FontSize = 11.5, FontWeight = FontWeight.Medium, Foreground = Brushes.White },
                    new TextBlock
                    {
                        Text = $"{(_snap.SkyboxObject != null ? "Skybox OK" : "No Skybox")} · {_snap.Cameras.Count} Camera{Plural(_snap.Cameras.Count)}",
                        FontSize = 9.5,
                        Foreground = new SolidColorBrush(Color.Parse("#8AA4CC"))
                    }
                }
            }
        };
        envBtn.Click += (_, _) =>
        {
            _viewMode = InspectorViewMode.SceneSetup;
            RebuildOutliner();
            RebuildInspector();
        };
        OutlinerPanel.Children.Add(envBtn);
    }

    void AddPlanetOutlinerRecursive(GameObject p, int depth, HashSet<GameObject> shown)
    {
        if (!shown.Add(p)) return;
        var pt = p.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
        bool hasSpawner = p.Behaviors.Any(b => b is PlanetPlayerSpawner);
        string sub = $"R {pt?.Radius ?? 0:0}m" + (hasSpawner ? " · Spawn" : "");
        AddOutlinerItem(p, SolarSystemBuilder.ResolvePlanetPreviewColor(p), sub, indent: depth * 14);
        foreach (var child in p.Children)
        {
            if (child.Behaviors.Any(b => b is PlanetTerrain))
                AddPlanetOutlinerRecursive(child, depth + 1, shown);
        }
    }

    void AddOutlinerHeader(string text)
        => OutlinerPanel.Children.Add(new TextBlock { Text = text, Classes = { "ss-section-hdr" } });

    void AddOutlinerHint(string text)
        => OutlinerPanel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.Parse("#5F7496")),
            Margin = new Thickness(10, 2, 6, 4)
        });

    void AddOutlinerItem(GameObject go, Color dotColor, string subtitle, int indent)
    {
        bool selected = _viewMode == InspectorViewMode.Auto && ReferenceEquals(go, _selected);
        var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*") };
        var dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = new SolidColorBrush(dotColor),
            Stroke = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
            StrokeThickness = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(indent, 0, 8, 0)
        };
        var textStack = new StackPanel { Spacing = 1 };
        textStack.Children.Add(new TextBlock
        {
            Text = go.Name,
            FontSize = 11.5,
            FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = new SolidColorBrush(selected ? Colors.White : Color.Parse("#D7E5FA")),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textStack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 9.5,
            Foreground = new SolidColorBrush(selected ? Color.Parse("#92CCFF") : Color.Parse("#7F97BD"))
        });

        grid.Children.Add(dot);
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        var btn = new Button
        {
            Classes = { "ss-outliner-item" },
            Content = grid,
            Background = selected ? new SolidColorBrush(Color.Parse("#1F345C")) : Brushes.Transparent,
            BorderBrush = selected ? new SolidColorBrush(Color.Parse("#4D90FF")) : Brushes.Transparent
        };
        btn.Click += (_, _) =>
        {
            _selected = go;
            _viewMode = InspectorViewMode.Auto;
            SelectionService.Set(go);
            MapCanvas.SetData(_snap, _selected);
            RebuildOutliner();
            RebuildInspector();
        };
        OutlinerPanel.Children.Add(btn);
    }

    // ───────────────────────────── Right Inspector ─────────────────────────────

    void RebuildInspector()
    {
        _syncPositionFields = null;
        _inspectedTarget = _selected;
        _inspectedMode = _viewMode;
        _inspectedBehaviorCount = _selected?.Behaviors.Count ?? -1;
        InspectorStack.Children.Clear();

        if (_viewMode == InspectorViewMode.SceneSetup || _selected == null)
        {
            BuildSceneSetupInspector();
            return;
        }

        if (_selected.Behaviors.OfType<PlanetTerrain>().FirstOrDefault() is { } pt)
        {
            BuildPlanetInspector(_selected, pt);
            return;
        }
        if (_selected.Behaviors.OfType<AsteroidField>().FirstOrDefault() is { } belt)
        {
            BuildAsteroidBeltInspector(_selected, belt);
            return;
        }
        if (_selected.Behaviors.OfType<Light>().FirstOrDefault() is { } light)
        {
            BuildStarInspector(_selected, light);
            return;
        }

        BuildSceneSetupInspector();
    }

    void BuildPlanetInspector(GameObject go, PlanetTerrain pt)
    {
        // 1. Header Card
        var hdr = MakeCard(accent: false);
        var hdrRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto") };
        hdrRow.Children.Add(new Ellipse
        {
            Width = 16,
            Height = 16,
            Fill = new SolidColorBrush(SolarSystemBuilder.ResolvePlanetPreviewColor(go)),
            Stroke = Brushes.White,
            StrokeThickness = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        var nameBox = new TextBox
        {
            Text = go.Name,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            MinHeight = 28,
            Padding = new Thickness(6, 3)
        };
        void CommitName()
        {
            var next = nameBox.Text?.Trim();
            if (!string.IsNullOrEmpty(next) && next != go.Name)
            {
                go.Name = next;
                NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            }
        }
        nameBox.LostFocus += (_, _) => CommitName();
        nameBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitName(); e.Handled = true; } };
        Grid.SetColumn(nameBox, 1);
        hdrRow.Children.Add(nameBox);

        var delBtn = new Button { Classes = { "ss-danger" }, Content = "Delete", Margin = new Thickness(6, 0, 0, 0) };
        delBtn.Click += (_, _) => DeleteBody(go);
        Grid.SetColumn(delBtn, 2);
        hdrRow.Children.Add(delBtn);
        hdr.Children.Add(hdrRow);

        var quickActions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var frameBtn = MakeSmallBtn("Frame in Scene", () => { SelectionService.Set(go); SelectionService.RequestFrame(go); });
        var moonBtn = MakeSmallBtn("+ Add Moon", OnAddMoon);
        var spawnHereBtn = MakeSmallBtn("Make Spawn World", () => MakeSpawnWorld(go));
        quickActions.Children.Add(frameBtn);
        quickActions.Children.Add(moonBtn);
        quickActions.Children.Add(spawnHereBtn);
        hdr.Children.Add(quickActions);

        // 2. Biome Map Card (Highlighted!)
        var biomeCard = MakeCard(accent: true, title: "Biome Map (.biomegraph)");
        var pathBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(pt.BiomeGraphPath) ? "(none assigned)" : pt.BiomeGraphPath,
            IsReadOnly = true,
            FontSize = 11,
            MinHeight = 26,
            Margin = new Thickness(0, 0, 0, 6)
        };
        biomeCard.Children.Add(pathBox);

        var projectGraphs = SolarSystemBuilder.DiscoverProjectBiomeGraphs();
        if (projectGraphs.Count > 0)
        {
            var comboRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
            var cmb = new ComboBox
            {
                ItemsSource = projectGraphs,
                FontSize = 11,
                Height = 26,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                PlaceholderText = "Select existing project biome graph…"
            };
            int curIdx = projectGraphs.FindIndex(p => string.Equals(p, pt.BiomeGraphPath?.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (curIdx >= 0) cmb.SelectedIndex = curIdx;
            var applyPickBtn = new Button { Classes = { "ss-btn" }, Content = "Use", Margin = new Thickness(6, 0, 0, 0) };
            applyPickBtn.Click += (_, _) =>
            {
                if (cmb.SelectedItem is string picked && !string.IsNullOrWhiteSpace(picked))
                {
                    AssignBiomeGraphAndRefresh(pt, picked);
                }
            };
            comboRow.Children.Add(cmb);
            Grid.SetColumn(applyPickBtn, 1);
            comboRow.Children.Add(applyPickBtn);
            biomeCard.Children.Add(comboRow);
        }

        var biomeBtns = new WrapPanel { Orientation = Orientation.Horizontal };
        var newGraphBtn = new Button { Classes = { "ss-accent" }, Content = "+ New Biome Map", Margin = new Thickness(0, 0, 5, 5) };
        newGraphBtn.Click += (_, _) => OnCreateNewBiomeMap(go, pt);
        var newVoxelGraphBtn = new Button { Classes = { "ss-btn" }, Content = "+ New (Voxel Water)", Margin = new Thickness(0, 0, 5, 5) };
        ToolTip.SetTip(newVoxelGraphBtn, "Create a new biome graph with 3D Voxel Water enabled");
        newVoxelGraphBtn.Click += (_, _) => OnCreateNewBiomeMap(go, pt, forceVoxelWater: true);
        var browseBtn = new Button { Classes = { "ss-btn" }, Content = "Browse Existing…", Margin = new Thickness(0, 0, 5, 5) };
        browseBtn.Click += async (_, _) => await OnBrowseBiomeMapAsync(pt);
        var openGraphBtn = new Button { Classes = { "ss-btn" }, Content = "Open in Biome Graph", Margin = new Thickness(0, 0, 5, 5) };
        openGraphBtn.Click += (_, _) => OpenBiomeGraphInEditor(pt);
        var rebuildBtn = new Button { Classes = { "ss-btn" }, Content = "Apply / Rebuild", Margin = new Thickness(0, 0, 5, 5) };
        rebuildBtn.Click += (_, _) =>
        {
            pt.RebuildFromSettings();
            NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            UpdateStatus($"Rebuilt planet '{go.Name}'.");
        };
        biomeBtns.Children.Add(newGraphBtn);
        biomeBtns.Children.Add(newVoxelGraphBtn);
        biomeBtns.Children.Add(browseBtn);
        biomeBtns.Children.Add(openGraphBtn);
        biomeBtns.Children.Add(rebuildBtn);
        biomeCard.Children.Add(biomeBtns);

        // 3. Orbit & Position Card (live-linked boxes + slider + 2D map drag)
        var orbCard = MakeCard(false, "Orbit & World Position");
        var wp0 = SceneGraphUtil.AccumulateWorld(go).Translation;
        double orbitDist0 = double.Hypot(wp0.X, wp0.Z);
        double orbitAngleDeg0 = Math.Atan2(wp0.Z, wp0.X) * (180.0 / Math.PI);
        if (orbitAngleDeg0 < 0) orbitAngleDeg0 += 360.0;

        bool syncingOrb = false;
        TextBox? tbX = null, tbY = null, tbZ = null, tbDist = null;
        Slider? slAngle = null;
        TextBlock? txtAngle = null;

        void SyncOrbitUi()
        {
            if (syncingOrb) return;
            syncingOrb = true;
            try
            {
                var cur = SceneGraphUtil.AccumulateWorld(go).Translation;
                double d = double.Hypot(cur.X, cur.Z);
                double a = Math.Atan2(cur.Z, cur.X) * (180.0 / Math.PI);
                if (a < 0) a += 360.0;
                if (tbX != null && !tbX.IsFocused) tbX.Text = cur.X.ToString("0.###", CultureInfo.InvariantCulture);
                if (tbY != null && !tbY.IsFocused) tbY.Text = cur.Y.ToString("0.###", CultureInfo.InvariantCulture);
                if (tbZ != null && !tbZ.IsFocused) tbZ.Text = cur.Z.ToString("0.###", CultureInfo.InvariantCulture);
                if (tbDist != null && !tbDist.IsFocused) tbDist.Text = d.ToString("0.##", CultureInfo.InvariantCulture);
                if (slAngle != null) slAngle.Value = a;
                if (txtAngle != null) txtAngle.Text = a.ToString("0.#", CultureInfo.InvariantCulture);
            }
            finally { syncingOrb = false; }
        }
        _syncPositionFields = SyncOrbitUi;

        tbX = AddFloatRow(orbCard, "World X", wp0.X, v =>
        {
            if (syncingOrb) return;
            var cur = SceneGraphUtil.AccumulateWorld(go).Translation;
            SceneGraphUtil.SetPositionWorld(go, new SN.Vector3(v, cur.Y, cur.Z));
            SyncOrbitUi();
            NotifyLiveChange(refreshMap: true);
        });
        tbY = AddFloatRow(orbCard, "World Y (Elev)", wp0.Y, v =>
        {
            if (syncingOrb) return;
            var cur = SceneGraphUtil.AccumulateWorld(go).Translation;
            SceneGraphUtil.SetPositionWorld(go, new SN.Vector3(cur.X, v, cur.Z));
            SyncOrbitUi();
            NotifyLiveChange(refreshMap: true);
        });
        tbZ = AddFloatRow(orbCard, "World Z", wp0.Z, v =>
        {
            if (syncingOrb) return;
            var cur = SceneGraphUtil.AccumulateWorld(go).Translation;
            SceneGraphUtil.SetPositionWorld(go, new SN.Vector3(cur.X, cur.Y, v));
            SyncOrbitUi();
            NotifyLiveChange(refreshMap: true);
        });
        tbDist = AddFloatRow(orbCard, "Orbit Dist (m)", (float)orbitDist0, d =>
        {
            if (syncingOrb) return;
            var cur = SceneGraphUtil.AccumulateWorld(go).Translation;
            double ang = Math.Atan2(cur.Z, cur.X);
            SceneGraphUtil.SetPositionWorld(go, new SN.Vector3((float)(Math.Cos(ang) * d), cur.Y, (float)(Math.Sin(ang) * d)));
            SyncOrbitUi();
            NotifyLiveChange(refreshMap: true);
        });
        (slAngle, txtAngle) = AddSliderRow(orbCard, "Orbit Angle°", (float)orbitAngleDeg0, 0f, 360f, deg =>
        {
            if (syncingOrb) return;
            var cur = SceneGraphUtil.AccumulateWorld(go).Translation;
            double d = double.Hypot(cur.X, cur.Z);
            if (d < 1.0) d = Math.Max(2000.0, pt.Radius * 3.0);
            double rad = deg * (Math.PI / 180.0);
            SceneGraphUtil.SetPositionWorld(go, new SN.Vector3((float)(Math.Cos(rad) * d), cur.Y, (float)(Math.Sin(rad) * d)));
            SyncOrbitUi();
            NotifyLiveChange(refreshMap: true);
        });

        // 4. Planet Terrain Fields Card
        var terrCard = MakeCard(false, "Planet Terrain Fields");
        AddFloatRow(terrCard, "Radius (m)", pt.Radius, v =>
        {
            pt.Radius = Math.Clamp(v, 50f, 50000f);
            NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            SchedulePlanetRebuild(pt);
        });

        // Quick Radius scale pills
        var scalePills = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var (lbl, rVal, lodVal) in new[] { ("Moon 300", 300f, 4), ("1× (1k)", 1000f, 5), ("2× (2k)", 2000f, 6), ("5× (5k)", 5000f, 8), ("10× (10k)", 10000f, 10) })
        {
            var pill = new Button { Classes = { "ss-pill" }, Content = lbl, Margin = new Thickness(0, 0, 4, 4) };
            pill.Click += (_, _) =>
            {
                pt.Radius = rVal;
                pt.MaxLodDepth = lodVal;
                pt.RebuildFromSettings();
                NotifyLiveChange(refreshMap: true, refreshOutliner: true);
                RebuildInspector();
                UpdateStatus($"Set '{go.Name}' radius to {rVal:0} m and rebuilt chunks.");
            };
            scalePills.Children.Add(pill);
        }
        terrCard.Children.Add(scalePills);

        // Seed row with randomize button
        var seedRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*,Auto"), Margin = new Thickness(0, 0, 0, 5) };
        seedRow.Children.Add(new TextBlock { Text = "Seed", Classes = { "ss-label" } });
        var seedBox = new TextBox { Text = pt.Seed.ToString(CultureInfo.InvariantCulture) };
        void CommitSeed()
        {
            if (int.TryParse(seedBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) && s != pt.Seed)
            {
                pt.Seed = s;
                NotifyLiveChange();
                SchedulePlanetRebuild(pt);
            }
        }
        seedBox.LostFocus += (_, _) => CommitSeed();
        seedBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitSeed(); e.Handled = true; } };
        Grid.SetColumn(seedBox, 1);
        seedRow.Children.Add(seedBox);
        var randBtn = new Button { Classes = { "ss-pill" }, Content = "Random", Margin = new Thickness(5, 0, 0, 0) };
        randBtn.Click += (_, _) =>
        {
            pt.Seed = _rng.Next(1, 999999);
            seedBox.Text = pt.Seed.ToString(CultureInfo.InvariantCulture);
            NotifyLiveChange();
            SchedulePlanetRebuild(pt);
        };
        Grid.SetColumn(randBtn, 2);
        seedRow.Children.Add(randBtn);
        terrCard.Children.Add(seedRow);

        AddSliderRow(terrCard, "Sea Level", pt.SeaLevelFraction, 0f, 1f, v => { pt.SeaLevelFraction = v; pt.SyncLiveConfig(updateWater: true); NotifyLiveChange(); });
        AddIntRow(terrCard, "Max LOD Depth", pt.MaxLodDepth, 2, 12, v => { pt.MaxLodDepth = v; pt.SyncLiveConfig(); NotifyLiveChange(); });
        AddIntRow(terrCard, "Chunk Size", pt.ChunkSize, 8, 64, v => { pt.ChunkSize = v; NotifyLiveChange(); SchedulePlanetRebuild(pt); });
        AddFloatRow(terrCard, "LOD Dist Mul", pt.LodDistanceMultiplier, v => { pt.LodDistanceMultiplier = Math.Clamp(v, 0.5f, 16f); pt.SyncLiveConfig(); NotifyLiveChange(); });
        AddIntRow(terrCard, "Max Chunks", pt.MaxActiveChunks, 16, 512, v => { pt.MaxActiveChunks = v; pt.SyncLiveConfig(); NotifyLiveChange(); });
        AddCheckRow(terrCard, "Enable Water", pt.EnableWater, v => { pt.EnableWater = v; pt.SyncLiveConfig(updateWater: true); NotifyLiveChange(); });
        AddCheckRow(terrCard, "Enable Caves", pt.EnableCaves, v => { pt.EnableCaves = v; pt.SyncLiveConfig(); NotifyLiveChange(); SchedulePlanetRebuild(pt); });
        AddCheckRow(terrCard, "Adaptive LOD", pt.EnableAdaptiveScheduling, v => { pt.EnableAdaptiveScheduling = v; pt.SyncLiveConfig(); NotifyLiveChange(); });
        AddFloatRow(terrCard, "Macro Freq", pt.MacroFrequency, v => { pt.MacroFrequency = MathF.Max(0.0001f, v); NotifyLiveChange(); SchedulePlanetRebuild(pt); });
        AddSliderRow(terrCard, "Ridge Strength", pt.RidgeStrength, 0f, 2f, v => { pt.RidgeStrength = v; NotifyLiveChange(); SchedulePlanetRebuild(pt); });
        AddSliderRow(terrCard, "Basin Strength", pt.BasinStrength, 0f, 2f, v => { pt.BasinStrength = v; NotifyLiveChange(); SchedulePlanetRebuild(pt); });
        AddSliderRow(terrCard, "Temp Bias", pt.TemperatureBias, -1f, 1f, v => { pt.TemperatureBias = v; NotifyLiveChange(); SchedulePlanetRebuild(pt); });
        AddSliderRow(terrCard, "Moisture Bias", pt.MoistureBias, -1f, 1f, v => { pt.MoistureBias = v; NotifyLiveChange(); SchedulePlanetRebuild(pt); });

        // 5. Water & Underwater Card
        var waterCard = MakeCard(false, "Water & Underwater Surface");
        AddCheckRow(waterCard, "Voxel Water (3D)", pt.UseVoxelWater, v =>
        {
            pt.UseVoxelWater = v;
            pt.SyncLiveConfig(updateWater: true);
            NotifyLiveChange();
            RebuildInspector();
        });
        if (pt.UseVoxelWater)
        {
            AddIntRow(waterCard, "  Voxel Water Res", pt.VoxelWaterResolution, 8, 32, v =>
            {
                pt.VoxelWaterResolution = v;
                pt.SyncLiveConfig(updateWater: true);
                NotifyLiveChange();
            });
            AddCheckRow(waterCard, "  Flood Dug Caves", pt.VoxelWaterFloodCaves, v =>
            {
                pt.VoxelWaterFloodCaves = v;
                pt.SyncLiveConfig(updateWater: true);
                NotifyLiveChange();
            });
        }
        AddSliderRow(waterCard, "Wave Scale", pt.WaterWaveScale, 0f, 3f, v => { pt.WaterWaveScale = v; NotifyLiveChange(); });
        AddSliderRow(waterCard, "Wave Speed", pt.WaterWaveSpeed, 0f, 3f, v => { pt.WaterWaveSpeed = v; NotifyLiveChange(); });
        AddSliderRow(waterCard, "Ripple Strength", pt.WaterRippleStrength, 0f, 2f, v => { pt.WaterRippleStrength = v; NotifyLiveChange(); });
        AddSliderRow(waterCard, "Roughness", pt.WaterRoughness, 0.02f, 0.8f, v => { pt.WaterRoughness = v; NotifyLiveChange(); });
        AddSliderRow(waterCard, "Reflectivity", pt.WaterReflectivity, 0f, 1.5f, v => { pt.WaterReflectivity = v; NotifyLiveChange(); });
        AddSliderRow(waterCard, "Transparency", pt.WaterTransparency, 0.15f, 1f, v => { pt.WaterTransparency = v; NotifyLiveChange(); });
        AddCheckRow(waterCard, "Surface Foam", pt.WaterFoamEnabled, v => { pt.WaterFoamEnabled = v; NotifyLiveChange(); });
        AddCheckRow(waterCard, "Custom Underwater", pt.CustomizeUnderwater, v => { pt.CustomizeUnderwater = v; NotifyLiveChange(); });
        AddSliderRow(waterCard, "UW God Rays", pt.UnderwaterGodRays, 0f, 1.5f, v => { pt.UnderwaterGodRays = v; NotifyLiveChange(); });
        AddSliderRow(waterCard, "UW Particles", pt.UnderwaterParticles, 0f, 1.5f, v => { pt.UnderwaterParticles = v; NotifyLiveChange(); });
        AddSliderRow(waterCard, "UW Absorption", pt.UnderwaterAbsorption, 0f, 2f, v => { pt.UnderwaterAbsorption = v; NotifyLiveChange(); });

        var orbitCard = MakeCard(false, "Orbit & Day Length");
        var orbit = go.GetComponent<OrbitalBody>();
        AddCheckRow(orbitCard, "Simulate Orbit", orbit != null, want =>
        {
            if (want && orbit == null) SolarSystemBuilder.AttachDefaultOrbit(go);
            else if (!want && orbit != null) go.RemoveBehavior(orbit);
            NotifyLiveChange();
            RebuildInspector();
        });
        if (orbit != null)
        {
            AddFloatRow(orbitCard, "Orbit Radius (m)", orbit.SemiMajorAxis, v => { orbit.SemiMajorAxis = MathF.Max(0f, v); NotifyLiveChange(); });
            AddFloatRow(orbitCard, "Orbit Period (s)", orbit.OrbitalPeriodSeconds, v => { orbit.OrbitalPeriodSeconds = MathF.Max(0f, v); NotifyLiveChange(); });
            AddSliderRow(orbitCard, "Eccentricity", orbit.Eccentricity, 0f, 0.9f, v => { orbit.Eccentricity = v; NotifyLiveChange(); });
            AddFloatRow(orbitCard, "Day Length (s)", orbit.RotationPeriodSeconds, v => { orbit.RotationPeriodSeconds = MathF.Max(0f, v); NotifyLiveChange(); });
            AddFloatRow(orbitCard, "Time Scale", orbit.TimeScale, v => { orbit.TimeScale = v; NotifyLiveChange(); });
            AddCheckRow(orbitCard, "Keep Occupied Planet Fixed", orbit.AnchorOccupiedPlanet, v => { orbit.AnchorOccupiedPlanet = v; NotifyLiveChange(); });
        }

        // 6. Atmosphere, Clouds, Rings & Aurora Card
        var atmoCard = MakeCard(false, "Atmosphere, Clouds, Rings & Aurora");
        var atmo = go.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
        AddCheckRow(atmoCard, "Has Atmosphere", atmo != null, want =>
        {
            if (want && atmo == null) go.AddBehavior(new PlanetAtmosphere());
            else if (!want && atmo != null) go.RemoveBehavior(atmo);
            NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            RebuildInspector();
        });
        if (atmo != null)
        {
            var presets = Enum.GetNames<PlanetAtmospherePreset>();
            AddComboRow(atmoCard, "Preset", presets, atmo.Preset.ToString(), val =>
            {
                if (Enum.TryParse<PlanetAtmospherePreset>(val, out var p))
                {
                    atmo.Preset = p;
                    NotifyLiveChange(refreshMap: true, refreshOutliner: true);
                    RebuildInspector();
                }
            });
            AddFloatRow(atmoCard, "Atmo Height", atmo.AtmosphereHeight, v => { atmo.AtmosphereHeight = MathF.Max(10f, v); NotifyLiveChange(); });
            AddSliderRow(atmoCard, "Atmo Blend", atmo.AtmosphereBlend, 0f, 1f, v => { atmo.AtmosphereBlend = v; NotifyLiveChange(); });
            AddCheckRow(atmoCard, "Day / Night Cycle", atmo.EnableDayNightCycle, v => { atmo.EnableDayNightCycle = v; atmo.RefreshPreviewState(); NotifyLiveChange(); });
            AddFloatRow(atmoCard, "Day Length (m)", atmo.DayLengthMinutes, v => { atmo.DayLengthMinutes = MathF.Max(0.25f, v); NotifyLiveChange(); });
            AddSliderRow(atmoCard, "Time Of Day", atmo.TimeOfDay, 0f, 1f, v => { atmo.TimeOfDay = v; atmo.RefreshPreviewState(); NotifyLiveChange(); });
            AddCheckRow(atmoCard, "Enable Clouds", atmo.EnableClouds, v => { atmo.EnableClouds = v; NotifyLiveChange(); });
            AddSliderRow(atmoCard, "Cloud Coverage", atmo.CloudCoverage, 0f, 1f, v => { atmo.CloudCoverage = v; NotifyLiveChange(); });
            AddSliderRow(atmoCard, "Cloud Speed", atmo.CloudSpeed, 0f, 0.2f, v => { atmo.CloudSpeed = v; NotifyLiveChange(); });
            AddCheckRow(atmoCard, "Planetary Rings", atmo.EnableRings, v => { atmo.EnableRings = v; NotifyLiveChange(refreshMap: true); RebuildInspector(); });
            if (atmo.EnableRings)
            {
                AddSliderRow(atmoCard, "Ring Inner Mul", atmo.RingInnerRadiusMul, 1.05f, 3f, v => { atmo.RingInnerRadiusMul = v; NotifyLiveChange(refreshMap: true); });
                AddSliderRow(atmoCard, "Ring Outer Mul", atmo.RingOuterRadiusMul, 1.2f, 4f, v => { atmo.RingOuterRadiusMul = v; NotifyLiveChange(refreshMap: true); });
                AddSliderRow(atmoCard, "Ring Tilt°", atmo.RingTiltDeg, -85f, 85f, v => { atmo.RingTiltDeg = v; NotifyLiveChange(); });
                AddSliderRow(atmoCard, "Ring Opacity", atmo.RingOpacity, 0.05f, 1f, v => { atmo.RingOpacity = v; NotifyLiveChange(refreshMap: true); });
            }
            AddCheckRow(atmoCard, "Polar Aurora", atmo.EnableAurora, v => { atmo.EnableAurora = v; atmo.RefreshPreviewState(); NotifyLiveChange(refreshMap: true); RebuildInspector(); });
            if (atmo.EnableAurora)
            {
                AddSliderRow(atmoCard, "Aurora Intensity", atmo.AuroraIntensity, 0f, 2f, v => { atmo.AuroraIntensity = v; NotifyLiveChange(); });
                AddSliderRow(atmoCard, "Aurora Min Lat", atmo.AuroraMinLatitude, 0f, 0.98f, v => { atmo.AuroraMinLatitude = v; NotifyLiveChange(); });
            }
        }

        // 7. Ecosystem & Companion Components Card
        var ecoCard = MakeCard(false, "Ecosystem, Weather & Streaming");
        AddCompanionToggle<PlanetCollider>(ecoCard, go, "Planet Collider (broad-phase)");
        var veg = AddCompanionToggle<PlanetVegetationSystem>(ecoCard, go, "Vegetation System");
        if (veg != null)
        {
            AddCheckRow(ecoCard, "  Auto Spawn", veg.AutoSpawn, v => { veg.AutoSpawn = v; NotifyLiveChange(); });
            AddCheckRow(ecoCard, "  GPU Trees", veg.UseGpuInstancedTrees, v => { veg.UseGpuInstancedTrees = v; NotifyLiveChange(); });
            AddCheckRow(ecoCard, "  Batch Grass", veg.BatchGrassPerLeaf, v => { veg.BatchGrassPerLeaf = v; NotifyLiveChange(); });
        }
        var weather = AddCompanionToggle<PlanetWeatherController>(ecoCard, go, "Weather Controller");
        if (weather != null)
        {
            AddCheckRow(ecoCard, "  Enable Weather", weather.EnableWeather, v => { weather.EnableWeather = v; NotifyLiveChange(); });
            AddCheckRow(ecoCard, "  Force Snow", weather.ForceSnowWeather, v => { weather.ForceSnowWeather = v; NotifyLiveChange(); });
            AddCheckRow(ecoCard, "  Drive Fog", weather.DrivePostProcessFog, v => { weather.DrivePostProcessFog = v; NotifyLiveChange(); });
        }
        var life = AddCompanionToggle<PlanetLifeStreaming>(ecoCard, go, "Life & Landmark POI Streaming");
        if (life != null)
        {
            AddTextRow(ecoCard, "  Pass-Through", life.PassThroughNodeTokens, v => { life.PassThroughNodeTokens = v; NotifyLiveChange(); });
        }
        var fauna = AddCompanionToggle<PlanetFaunaTableBehavior>(ecoCard, go, "Fauna Spawner");
        if (fauna != null)
        {
            AddIntRow(ecoCard, "  Max Active", fauna.MaxTotalActiveFauna, 0, 128, v => { fauna.MaxTotalActiveFauna = v; NotifyLiveChange(); });
            AddTextRow(ecoCard, "  Assets Folder", fauna.FaunaAssetsFolder, v => { fauna.FaunaAssetsFolder = v; NotifyLiveChange(); });
        }

        // 8. Scene Objects & Player Spawner Card
        var objCard = MakeCard(false, "Scene Objects & Player Spawn");
        var spawner = AddCompanionToggle<PlanetPlayerSpawner>(objCard, go, "Player Spawner on this Planet");
        if (spawner != null)
        {
            AddFloatRow(objCard, "  Spawn Lat°", spawner.LatitudeDegrees, v => { spawner.LatitudeDegrees = Math.Clamp(v, -90f, 90f); NotifyLiveChange(); });
            AddFloatRow(objCard, "  Spawn Lon°", spawner.LongitudeDegrees, v => { spawner.LongitudeDegrees = v; NotifyLiveChange(); });
            AddFloatRow(objCard, "  Capsule H", spawner.CapsuleHeight, v => { spawner.CapsuleHeight = MathF.Max(0.5f, v); NotifyLiveChange(); });
            AddCheckRow(objCard, "  First Person", spawner.FirstPerson, v => { spawner.FirstPerson = v; NotifyLiveChange(); });
            AddCheckRow(objCard, "  Planet Tool", spawner.AttachPlanetTool, v => { spawner.AttachPlanetTool = v; NotifyLiveChange(); });
            AddCheckRow(objCard, "  Post Process", spawner.AttachPostProcess, v => { spawner.AttachPostProcess = v; NotifyLiveChange(); });
        }

        objCard.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.Parse("#233350")), Margin = new Thickness(0, 6, 0, 6) });
        objCard.Children.Add(new TextBlock { Text = "Place Scene Object on Surface", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#C4DAF8")), Margin = new Thickness(0, 0, 0, 5) });

        AddTextRow(objCard, "Object Name", _placeName, v => _placeName = v);
        AddComboRow(objCard, "Primitive", new[] { "Cube", "Sphere", "Cylinder", "Cone", "Empty" }, _placePrimitive, v => _placePrimitive = v);

        var assetRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*,Auto"), Margin = new Thickness(0, 0, 0, 5) };
        assetRow.Children.Add(new TextBlock { Text = "Prefab / Model", Classes = { "ss-label" } });
        var assetBox = new TextBox { Text = _placeAssetPath, PlaceholderText = "(optional)" };
        assetBox.LostFocus += (_, _) => _placeAssetPath = assetBox.Text?.Trim() ?? "";
        assetBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _placeAssetPath = assetBox.Text?.Trim() ?? ""; e.Handled = true; } };
        Grid.SetColumn(assetBox, 1);
        assetRow.Children.Add(assetBox);
        var pickAssetBtn = new Button { Classes = { "ss-pill" }, Content = "…", Margin = new Thickness(4, 0, 0, 0) };
        pickAssetBtn.Click += async (_, _) =>
        {
            var picked = await PickAssetFileAsync("Select Prefab or 3D Model", new[] { "*.prefab", "*.fbx", "*.obj", "*.gltf", "*.glb", "*.dae" });
            if (!string.IsNullOrWhiteSpace(picked))
            {
                _placeAssetPath = picked;
                assetBox.Text = picked;
            }
        };
        Grid.SetColumn(pickAssetBtn, 2);
        assetRow.Children.Add(pickAssetBtn);
        objCard.Children.Add(assetRow);

        AddFloatRow(objCard, "Surface Lat°", _placeLat, v => _placeLat = Math.Clamp(v, -90f, 90f));
        AddFloatRow(objCard, "Surface Lon°", _placeLon, v => _placeLon = v);
        AddFloatRow(objCard, "Height Offset", _placeLift, v => _placeLift = v);

        var placeBtn = new Button { Classes = { "ss-accent" }, Content = "Place on Planet Surface", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 6) };
        placeBtn.Click += (_, _) =>
        {
            _suppressSceneRefresh = true;
            GameObject? placed;
            try
            {
                placed = SolarSystemBuilder.PlaceObjectOnPlanetSurface(
                    go, _placeName, _placeLat, _placeLon, _placeLift,
                    string.IsNullOrWhiteSpace(_placeAssetPath) ? null : _placeAssetPath,
                    _placePrimitive);
            }
            finally { _suppressSceneRefresh = false; }

            if (placed != null)
            {
                SelectionService.Set(placed);
                RebuildInspector();
                UpdateStatus($"Placed '{placed.Name}' on '{go.Name}' at ({_placeLat:0.#}°, {_placeLon:0.#}°).");
            }
        };
        objCard.Children.Add(placeBtn);

        // Existing authored child objects on this planet
        var surfaceObjects = go.Children.Where(c => !c.IsRuntimeGenerated && !c.Behaviors.Any(b => b is PlanetTerrain)).ToList();
        if (surfaceObjects.Count > 0)
        {
            objCard.Children.Add(new TextBlock
            {
                Text = $"Attached Scene Objects ({surfaceObjects.Count})",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.Parse("#839BC2")),
                Margin = new Thickness(0, 4, 0, 4)
            });
            foreach (var child in surfaceObjects)
            {
                var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto,Auto"), Margin = new Thickness(0, 1) };
                var selChildBtn = new Button
                {
                    Classes = { "ss-btn" },
                    Height = 22,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Content = child.Name
                };
                selChildBtn.Click += (_, _) => { SelectionService.Set(child); SelectionService.RequestFrame(child); };
                var rmBtn = new Button { Classes = { "ss-danger" }, Height = 22, Content = "×", Padding = new Thickness(6, 0), Margin = new Thickness(4, 0, 0, 0) };
                rmBtn.Click += (_, _) => { child.RemoveFromParent(); NotifyLiveChange(); RebuildInspector(); };
                row.Children.Add(selChildBtn);
                Grid.SetColumn(rmBtn, 1);
                row.Children.Add(rmBtn);
                objCard.Children.Add(row);
            }
        }
    }

    void BuildStarInspector(GameObject go, Light light)
    {
        var hdr = MakeCard(false);
        var hdrRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto") };
        var nameBox = new TextBox { Text = go.Name, FontSize = 13, FontWeight = FontWeight.SemiBold, MinHeight = 28 };
        void CommitName()
        {
            var next = nameBox.Text?.Trim();
            if (!string.IsNullOrEmpty(next) && next != go.Name)
            {
                go.Name = next;
                NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            }
        }
        nameBox.LostFocus += (_, _) => CommitName();
        nameBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitName(); e.Handled = true; } };
        var delBtn = new Button { Classes = { "ss-danger" }, Content = "Delete", Margin = new Thickness(6, 0, 0, 0) };
        delBtn.Click += (_, _) => DeleteBody(go);
        hdrRow.Children.Add(nameBox);
        Grid.SetColumn(delBtn, 1);
        hdrRow.Children.Add(delBtn);
        hdr.Children.Add(hdrRow);

        var starCard = MakeCard(true, "Star / Sun Light");
        AddComboRow(starCard, "Light Type", Enum.GetNames<LightType>(), light.Type.ToString(), v =>
        {
            if (Enum.TryParse<LightType>(v, out var lt)) { light.Type = lt; NotifyLiveChange(refreshMap: true, refreshOutliner: true); RebuildInspector(); }
        });
        AddSliderRow(starCard, "Intensity", light.Intensity, 0.05f, 5f, v => { light.Intensity = v; NotifyLiveChange(refreshMap: true, refreshOutliner: true); });
        AddCheckRow(starCard, "Use Kelvin Temp", light.UseColorTemperature, v => { light.UseColorTemperature = v; NotifyLiveChange(refreshMap: true, refreshOutliner: true); });
        AddSliderRow(starCard, "Temperature (K)", light.ColorTemperature, 1800f, 15000f, v =>
        {
            light.ColorTemperature = v;
            light.Color = SolarSystemBuilder.KelvinToPreviewColor(v);
            NotifyLiveChange(refreshMap: true, refreshOutliner: true);
        });

        var starPills = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 6) };
        foreach (var (lbl, k, inten) in new[] { ("Red Dwarf 3000K", 3000f, 0.9f), ("Yellow Sun 5800K", 5800f, 1.15f), ("White Star 7500K", 7500f, 1.25f), ("Blue Giant 11000K", 11000f, 1.4f) })
        {
            var pill = new Button { Classes = { "ss-pill" }, Content = lbl, Margin = new Thickness(0, 0, 4, 4) };
            pill.Click += (_, _) =>
            {
                light.UseColorTemperature = true;
                light.ColorTemperature = k;
                light.Color = SolarSystemBuilder.KelvinToPreviewColor(k);
                light.Intensity = inten;
                NotifyLiveChange(refreshMap: true, refreshOutliner: true);
                RebuildInspector();
            };
            starPills.Children.Add(pill);
        }
        starCard.Children.Add(starPills);

        AddCheckRow(starCard, "Cast Shadows", light.CastShadows, v => { light.CastShadows = v; NotifyLiveChange(); });
        if (light.Type == LightType.Directional)
        {
            AddIntRow(starCard, "Cascades", light.CascadeCount, 1, 4, v => { light.CascadeCount = v; NotifyLiveChange(); });
            AddIntRow(starCard, "Shadow Res", light.ShadowResolution, 256, 4096, v => { light.ShadowResolution = v; NotifyLiveChange(); });
        }
        else
        {
            AddFloatRow(starCard, "Range (m)", light.Range, v => { light.Range = MathF.Max(10f, v); NotifyLiveChange(); });
        }

        var posCard = MakeCard(false, "Position & Direction");
        TextBox? sPosX = null, sPosY = null, sPosZ = null;
        _syncPositionFields = () =>
        {
            if (sPosX != null && !sPosX.IsFocused) sPosX.Text = go.Transform.Position.X.ToString("0.###", CultureInfo.InvariantCulture);
            if (sPosY != null && !sPosY.IsFocused) sPosY.Text = go.Transform.Position.Y.ToString("0.###", CultureInfo.InvariantCulture);
            if (sPosZ != null && !sPosZ.IsFocused) sPosZ.Text = go.Transform.Position.Z.ToString("0.###", CultureInfo.InvariantCulture);
        };
        sPosX = AddFloatRow(posCard, "Pos X", (float)go.Transform.Position.X, v => { go.Transform.Position = new Vector3(v, go.Transform.Position.Y, go.Transform.Position.Z); NotifyLiveChange(refreshMap: true); });
        sPosY = AddFloatRow(posCard, "Pos Y", (float)go.Transform.Position.Y, v => { go.Transform.Position = new Vector3(go.Transform.Position.X, v, go.Transform.Position.Z); NotifyLiveChange(refreshMap: true); });
        sPosZ = AddFloatRow(posCard, "Pos Z", (float)go.Transform.Position.Z, v => { go.Transform.Position = new Vector3(go.Transform.Position.X, go.Transform.Position.Y, v); NotifyLiveChange(refreshMap: true); });
        AddFloatRow(posCard, "Rot Pitch°", (float)go.Transform.Rotation.X, v => { go.Transform.Rotation = new Vector3(v, go.Transform.Rotation.Y, go.Transform.Rotation.Z); NotifyLiveChange(); });
        AddFloatRow(posCard, "Rot Yaw°", (float)go.Transform.Rotation.Y, v => { go.Transform.Rotation = new Vector3(go.Transform.Rotation.X, v, go.Transform.Rotation.Z); NotifyLiveChange(); });
    }

    void BuildAsteroidBeltInspector(GameObject go, AsteroidField belt)
    {
        var hdr = MakeCard(false);
        var hdrRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto") };
        var nameBox = new TextBox { Text = go.Name, FontSize = 13, FontWeight = FontWeight.SemiBold, MinHeight = 28 };
        void CommitName()
        {
            var next = nameBox.Text?.Trim();
            if (!string.IsNullOrEmpty(next) && next != go.Name)
            {
                go.Name = next;
                NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            }
        }
        nameBox.LostFocus += (_, _) => CommitName();
        nameBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitName(); e.Handled = true; } };
        var delBtn = new Button { Classes = { "ss-danger" }, Content = "Delete", Margin = new Thickness(6, 0, 0, 0) };
        delBtn.Click += (_, _) => DeleteBody(go);
        hdrRow.Children.Add(nameBox);
        Grid.SetColumn(delBtn, 1);
        hdrRow.Children.Add(delBtn);
        hdr.Children.Add(hdrRow);

        var fieldCard = MakeCard(true, "Asteroid Belt Settings");
        AddIntRow(fieldCard, "Rock Count", belt.Count, 1, 512, v => { belt.Count = v; NotifyLiveChange(refreshMap: true, refreshOutliner: true); ScheduleBeltRespawn(belt); });
        AddFloatRow(fieldCard, "Field Radius", belt.FieldRadius, v => { belt.FieldRadius = MathF.Max(10f, v); NotifyLiveChange(refreshMap: true, refreshOutliner: true); ScheduleBeltRespawn(belt); });
        AddFloatRow(fieldCard, "Min Rock R", belt.MinRadius, v => { belt.MinRadius = MathF.Max(0.1f, v); NotifyLiveChange(); ScheduleBeltRespawn(belt); });
        AddFloatRow(fieldCard, "Max Rock R", belt.MaxRadius, v => { belt.MaxRadius = MathF.Max(belt.MinRadius + 0.1f, v); NotifyLiveChange(); ScheduleBeltRespawn(belt); });
        AddIntRow(fieldCard, "Seed", belt.Seed, 1, int.MaxValue, v => { belt.Seed = v; NotifyLiveChange(refreshMap: true); ScheduleBeltRespawn(belt); });

        var texRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*,Auto"), Margin = new Thickness(0, 0, 0, 5) };
        texRow.Children.Add(new TextBlock { Text = "Base Texture", Classes = { "ss-label" } });
        var texBox = new TextBox { Text = belt.BaseTexture };
        void CommitBeltTex() { belt.BaseTexture = texBox.Text?.Trim() ?? ""; NotifyLiveChange(); ScheduleBeltRespawn(belt); }
        texBox.LostFocus += (_, _) => CommitBeltTex();
        texBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitBeltTex(); e.Handled = true; } };
        Grid.SetColumn(texBox, 1);
        texRow.Children.Add(texBox);
        var pickTex = new Button { Classes = { "ss-pill" }, Content = "…", Margin = new Thickness(4, 0, 0, 0) };
        pickTex.Click += async (_, _) =>
        {
            var picked = await PickAssetFileAsync("Select Asteroid Base Texture", new[] { "*.png", "*.jpg", "*.jpeg", "*.tga", "*.webp" });
            if (!string.IsNullOrWhiteSpace(picked)) { belt.BaseTexture = picked; texBox.Text = picked; NotifyLiveChange(); ScheduleBeltRespawn(belt); }
        };
        Grid.SetColumn(pickTex, 2);
        texRow.Children.Add(pickTex);
        fieldCard.Children.Add(texRow);

        var respawnBtn = new Button { Classes = { "ss-accent" }, Content = "Respawn Asteroid Belt Now", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 2) };
        respawnBtn.Click += (_, _) =>
        {
            belt.Respawn();
            NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            UpdateStatus($"Respawned '{go.Name}' ({belt.Count} rocks).");
        };
        fieldCard.Children.Add(respawnBtn);

        var posCard = MakeCard(false, "Belt Center Position");
        TextBox? bPosX = null, bPosY = null, bPosZ = null;
        _syncPositionFields = () =>
        {
            if (bPosX != null && !bPosX.IsFocused) bPosX.Text = go.Transform.Position.X.ToString("0.###", CultureInfo.InvariantCulture);
            if (bPosY != null && !bPosY.IsFocused) bPosY.Text = go.Transform.Position.Y.ToString("0.###", CultureInfo.InvariantCulture);
            if (bPosZ != null && !bPosZ.IsFocused) bPosZ.Text = go.Transform.Position.Z.ToString("0.###", CultureInfo.InvariantCulture);
        };
        bPosX = AddFloatRow(posCard, "Pos X", (float)go.Transform.Position.X, v => { go.Transform.Position = new Vector3(v, go.Transform.Position.Y, go.Transform.Position.Z); NotifyLiveChange(refreshMap: true); });
        bPosY = AddFloatRow(posCard, "Pos Y", (float)go.Transform.Position.Y, v => { go.Transform.Position = new Vector3(go.Transform.Position.X, v, go.Transform.Position.Z); NotifyLiveChange(refreshMap: true); });
        bPosZ = AddFloatRow(posCard, "Pos Z", (float)go.Transform.Position.Z, v => { go.Transform.Position = new Vector3(go.Transform.Position.X, go.Transform.Position.Y, v); NotifyLiveChange(refreshMap: true); });
    }

    void BuildSceneSetupInspector()
    {
        var skyCard = MakeCard(true, "Space Skybox");
        var sky = _snap.SkyboxObject?.Behaviors.OfType<Skybox>().FirstOrDefault();
        if (sky == null)
        {
            skyCard.Children.Add(new TextBlock { Text = "No Skybox in the scene yet.", Classes = { "ss-label" }, Margin = new Thickness(0, 0, 0, 6) });
            var addSky = new Button { Classes = { "ss-accent" }, Content = "+ Add Space Skybox" };
            addSky.Click += (_, _) => { SolarSystemBuilder.EnsureSpaceSkybox(); RefreshAll(false); };
            skyCard.Children.Add(addSky);
        }
        else
        {
            AddTextRow(skyCard, "Top Color", sky.Top.ToString(), v => { if (Color.TryParse(v, out var c)) { sky.Top = c; NotifyLiveChange(); } });
            AddTextRow(skyCard, "Bottom Color", sky.Bottom.ToString(), v => { if (Color.TryParse(v, out var c)) { sky.Bottom = c; NotifyLiveChange(); } });
            AddSliderRow(skyCard, "Ambient", sky.Ambient, 0.05f, 1.5f, v => { sky.Ambient = v; NotifyLiveChange(); });

            var themePills = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 6) };
            foreach (var (lbl, top, bot, amb) in new[]
            {
                ("Deep Space", "#040712", "#020309", 0.24f),
                ("Violet Nebula", "#140729", "#050310", 0.28f),
                ("Cyan Void", "#061626", "#02070E", 0.26f),
                ("Warm Dust", "#1A100A", "#090503", 0.30f)
            })
            {
                var p = new Button { Classes = { "ss-pill" }, Content = lbl, Margin = new Thickness(0, 0, 4, 4) };
                p.Click += (_, _) =>
                {
                    sky.Top = Color.Parse(top);
                    sky.Bottom = Color.Parse(bot);
                    sky.Ambient = amb;
                    NotifyLiveChange();
                    RebuildInspector();
                };
                themePills.Children.Add(p);
            }
            skyCard.Children.Add(themePills);

            var texRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*,Auto"), Margin = new Thickness(0, 0, 0, 4) };
            texRow.Children.Add(new TextBlock { Text = "Sky / HDRI", Classes = { "ss-label" } });
            var pathBox = new TextBox { Text = sky.Mode == SkyMode.Hdri ? (sky.HdriPath ?? "") : (sky.TexturePath ?? "") };
            void CommitSkyPath()
            {
                var p = pathBox.Text?.Trim() ?? "";
                if (p.EndsWith(".hdr", StringComparison.OrdinalIgnoreCase))
                {
                    sky.Mode = SkyMode.Hdri;
                    sky.HdriPath = p;
                }
                else
                {
                    sky.Mode = SkyMode.Gradient;
                    sky.TexturePath = string.IsNullOrEmpty(p) ? null : p;
                }
                NotifyLiveChange();
            }
            pathBox.LostFocus += (_, _) => CommitSkyPath();
            pathBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitSkyPath(); e.Handled = true; } };
            Grid.SetColumn(pathBox, 1);
            texRow.Children.Add(pathBox);
            var pick = new Button { Classes = { "ss-pill" }, Content = "…", Margin = new Thickness(4, 0, 0, 0) };
            pick.Click += async (_, _) =>
            {
                var picked = await PickAssetFileAsync("Select Skybox Texture or HDRI", new[] { "*.hdr", "*.png", "*.jpg", "*.jpeg", "*.webp" });
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    if (picked.EndsWith(".hdr", StringComparison.OrdinalIgnoreCase))
                    {
                        sky.Mode = SkyMode.Hdri;
                        sky.HdriPath = picked;
                    }
                    else
                    {
                        sky.Mode = SkyMode.Gradient;
                        sky.TexturePath = picked;
                    }
                    pathBox.Text = picked;
                    NotifyLiveChange();
                }
            };
            Grid.SetColumn(pick, 2);
            texRow.Children.Add(pick);
            skyCard.Children.Add(texRow);
        }

        var camCard = MakeCard(false, "Main Camera & Clipping");
        var camGo = _snap.Cameras.FirstOrDefault(c => c.Behaviors.OfType<Camera>().Any(x => x.IsMain))
            ?? _snap.Cameras.FirstOrDefault();
        var cam = camGo?.Behaviors.OfType<Camera>().FirstOrDefault();
        if (cam == null)
        {
            camCard.Children.Add(new TextBlock { Text = "No Camera in the scene yet.", Classes = { "ss-label" }, Margin = new Thickness(0, 0, 0, 6) });
            var addCam = new Button { Classes = { "ss-accent" }, Content = "+ Add Main Camera" };
            addCam.Click += (_, _) => { SolarSystemBuilder.EnsureMainCamera(); RefreshAll(false); };
            camCard.Children.Add(addCam);
        }
        else
        {
            AddSliderRow(camCard, "Field Of View", cam.FieldOfView, 30f, 110f, v => { cam.FieldOfView = v; NotifyLiveChange(); });
            AddFloatRow(camCard, "Near Clip", cam.Near, v => { cam.Near = Math.Clamp(v, 0.01f, 10f); NotifyLiveChange(); });
            AddFloatRow(camCard, "Far Clip", cam.Far, v => { cam.Far = MathF.Max(100f, v); NotifyLiveChange(); });
            var fitBtn = new Button { Classes = { "ss-btn" }, Content = "Auto-Fit Far Clip to Solar System", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 0) };
            fitBtn.Click += (_, _) =>
            {
                cam.Far = SolarSystemBuilder.ComputeRecommendedFarClip(_snap);
                NotifyLiveChange();
                RebuildInspector();
                UpdateStatus($"Set Main Camera Far Clip to {cam.Far:0} m.");
            };
            camCard.Children.Add(fitBtn);
        }
    }

    // ───────────────────────────── Biome Graph Helpers ─────────────────────────────

    MainWindow? ResolveMainWindow()
    {
        return this.FindAncestorOfType<MainWindow>()
            ?? (TopLevel.GetTopLevel(this) as MainWindow)
            ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;
    }

    bool IsInFloatingWindow() => TopLevel.GetTopLevel(this) is not MainWindow;

    void OnCreateNewBiomeMap(GameObject planetGo, PlanetTerrain pt, bool forceVoxelWater = false)
    {
        try
        {
            bool useVoxel = forceVoxelWater || pt.UseVoxelWater;
            var (rel, abs) = SolarSystemBuilder.CreateNewBiomeGraphFile(
                $"{planetGo.Name}Biomes",
                SelectedArchetype(),
                assignToPlanet: pt,
                useVoxelWater: useVoxel,
                voxelWaterResolution: pt.VoxelWaterResolution,
                voxelWaterFloodCaves: pt.VoxelWaterFloodCaves);
            NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            RebuildInspector();
            UpdateStatus($"Created & assigned new biome map '{rel}'" + (useVoxel ? " (3D Voxel Water ON)." : "."));

            var main = ResolveMainWindow();
            main?.OpenBiomeGraphEditor(abs, preferFloat: IsInFloatingWindow());
        }
        catch (Exception ex)
        {
            UpdateStatus($"Failed to create biome map: {ex.Message}");
        }
    }

    async Task OnBrowseBiomeMapAsync(PlanetTerrain pt)
    {
        var picked = await PickAssetFileAsync("Select Existing Biome Graph", new[] { "*.biomegraph" });
        if (!string.IsNullOrWhiteSpace(picked))
            AssignBiomeGraphAndRefresh(pt, picked);
    }

    void AssignBiomeGraphAndRefresh(PlanetTerrain pt, string path)
    {
        _suppressSceneRefresh = true;
        try { SolarSystemBuilder.AssignBiomeGraph(pt, path); }
        finally { _suppressSceneRefresh = false; }

        RefreshAll(fitMap: false);
        UpdateStatus($"Assigned biome map '{pt.BiomeGraphPath}' and rebuilt planet.");
    }

    void OpenBiomeGraphInEditor(PlanetTerrain pt)
    {
        var main = ResolveMainWindow();
        if (main == null)
        {
            UpdateStatus("Could not locate MainWindow to open Biome Graph.");
            return;
        }

        string? resolved = ResolveBiomeGraphPath(pt.BiomeGraphPath);
        if (resolved == null)
        {
            // Still open the Biome Graph editor so the user can author/save a graph right away.
            main.OpenBiomeGraphEditor(null, preferFloat: IsInFloatingWindow());
            UpdateStatus(string.IsNullOrWhiteSpace(pt.BiomeGraphPath)
                ? "Opened Biome Graph (no graph assigned to this planet yet)."
                : $"Graph '{pt.BiomeGraphPath}' not found on disk — opened Biome Graph.");
            return;
        }

        main.OpenBiomeGraphEditor(resolved, preferFloat: IsInFloatingWindow());
        UpdateStatus($"Opened '{Path.GetFileName(resolved)}' in Biome Graph.");
    }

    static string? ResolveBiomeGraphPath(string? storedPath)
    {
        if (string.IsNullOrWhiteSpace(storedPath)) return null;
        string norm = storedPath.Trim()
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(norm))
            return File.Exists(norm) ? norm : null;

        string? root = ProjectService.Current?.RootPath;
        if (!string.IsNullOrEmpty(root))
        {
            string candidate = Path.GetFullPath(Path.Combine(root, norm));
            if (File.Exists(candidate)) return candidate;
        }

        string full = Path.GetFullPath(norm);
        return File.Exists(full) ? full : null;
    }

    void MakeSpawnWorld(GameObject targetPlanet)
    {
        _suppressSceneRefresh = true;
        try
        {
            foreach (var p in _snap.Planets)
            {
                if (ReferenceEquals(p, targetPlanet)) continue;
                foreach (var sp in p.Behaviors.OfType<PlanetPlayerSpawner>().ToList())
                    p.RemoveBehavior(sp);
            }
            if (!targetPlanet.Behaviors.Any(b => b is PlanetPlayerSpawner))
            {
                targetPlanet.AddBehavior(new PlanetPlayerSpawner
                {
                    SpawnOnStart = true,
                    FirstPerson = true,
                    AttachPlanetTool = true,
                    AttachPostProcess = true
                });
            }
            SceneService.NotifyChanged();
        }
        finally { _suppressSceneRefresh = false; }

        RefreshAll(fitMap: false);
        UpdateStatus($"'{targetPlanet.Name}' is now the Play-mode spawn world.");
    }

    async Task<string?> PickAssetFileAsync(string title, string[] patterns)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return null;

        IStorageFolder? startFolder = null;
        string? root = ProjectService.Current?.RootPath;
        if (!string.IsNullOrWhiteSpace(root))
        {
            string assets = Path.Combine(root, "Assets");
            string dir = Directory.Exists(assets) ? assets : root;
            try { startFolder = await top.StorageProvider.TryGetFolderFromPathAsync(dir); }
            catch { }
        }

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = startFolder,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(title) { Patterns = patterns }
            }
        });
        var f = files.FirstOrDefault();
        string? abs = f?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(abs)) return null;

        if (!string.IsNullOrWhiteSpace(root))
        {
            try
            {
                string rel = Path.GetRelativePath(root, abs);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                    return rel.Replace('\\', '/');
            }
            catch { }
        }
        return abs;
    }

    // ───────────────────────────── UI Builder Helpers ─────────────────────────────

    void SchedulePlanetRebuild(PlanetTerrain pt)
    {
        _pendingRebuildPlanet = pt;
        _planetRebuildTimer.Stop();
        _planetRebuildTimer.Start();
    }

    void ScheduleBeltRespawn(AsteroidField belt)
    {
        _pendingRespawnBelt = belt;
        _beltRespawnTimer.Stop();
        _beltRespawnTimer.Start();
    }

    void NotifyLiveChange(bool refreshMap = false, bool refreshOutliner = false)
    {
        _suppressSceneRefresh = true;
        try
        {
            SceneService.NotifyChanged();
            SceneService.RequestFrame();
        }
        finally { _suppressSceneRefresh = false; }

        if (refreshMap) MapCanvas.SetData(_snap, _selected);
        if (refreshOutliner) RebuildOutliner();
    }

    StackPanel MakeCard(bool accent, string? title = null)
    {
        var stack = new StackPanel { Spacing = 2 };
        if (!string.IsNullOrWhiteSpace(title))
            stack.Children.Add(new TextBlock { Text = title, Classes = { "ss-card-title" } });
        var border = new Border
        {
            Classes = { accent ? "ss-card-accent" : "ss-card" },
            Child = stack
        };
        InspectorStack.Children.Add(border);
        return stack;
    }

    static Button MakeSmallBtn(string text, Action onClick)
    {
        var b = new Button { Classes = { "ss-pill" }, Content = text, Margin = new Thickness(0, 0, 5, 4) };
        b.Click += (_, _) => onClick();
        return b;
    }

    T? AddCompanionToggle<T>(StackPanel parent, GameObject go, string label) where T : Behavior, new()
    {
        var existing = go.Behaviors.OfType<T>().FirstOrDefault();
        AddCheckRow(parent, label, existing != null, want =>
        {
            if (want && existing == null) go.AddBehavior(new T());
            else if (!want && existing != null) go.RemoveBehavior(existing);
            NotifyLiveChange(refreshMap: true, refreshOutliner: true);
            RebuildInspector();
        });
        return existing;
    }

    static void AddCheckRow(StackPanel parent, string label, bool current, Action<bool> onChanged)
    {
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = current,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#CBD9F0")),
            Margin = new Thickness(0, 1, 0, 2)
        };
        cb.IsCheckedChanged += (_, _) => onChanged(cb.IsChecked == true);
        parent.Children.Add(cb);
    }

    static TextBox AddTextRow(StackPanel parent, string label, string current, Action<string> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*"), Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "ss-label" } });
        var tb = new TextBox { Text = current ?? "" };
        void Commit() => onChanged(tb.Text ?? "");
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        Grid.SetColumn(tb, 1);
        row.Children.Add(tb);
        parent.Children.Add(row);
        return tb;
    }

    static TextBox AddFloatRow(StackPanel parent, string label, float current, Action<float> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*"), Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "ss-label" } });
        var tb = new TextBox { Text = current.ToString("0.###", CultureInfo.InvariantCulture) };
        void Commit()
        {
            if (float.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v))
                onChanged(v);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        Grid.SetColumn(tb, 1);
        row.Children.Add(tb);
        parent.Children.Add(row);
        return tb;
    }

    static TextBox AddIntRow(StackPanel parent, string label, int current, int min, int max, Action<int> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*"), Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "ss-label" } });
        var tb = new TextBox { Text = current.ToString(CultureInfo.InvariantCulture) };
        void Commit()
        {
            if (int.TryParse(tb.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            {
                v = Math.Clamp(v, min, max);
                tb.Text = v.ToString(CultureInfo.InvariantCulture);
                onChanged(v);
            }
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        Grid.SetColumn(tb, 1);
        row.Children.Add(tb);
        parent.Children.Add(row);
        return tb;
    }

    static (Slider Slider, TextBlock ValueText) AddSliderRow(StackPanel parent, string label, float current, float min, float max, Action<float> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*,46"), Margin = new Thickness(0, 0, 0, 4) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "ss-label" } });
        var valTxt = new TextBlock
        {
            Text = current.ToString("0.##", CultureInfo.InvariantCulture),
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.Parse("#B5CAEC")),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(current, min, max),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        slider.ValueChanged += (_, e) =>
        {
            float v = (float)e.NewValue;
            valTxt.Text = v.ToString("0.##", CultureInfo.InvariantCulture);
            onChanged(v);
        };
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(valTxt, 2);
        row.Children.Add(slider);
        row.Children.Add(valTxt);
        parent.Children.Add(row);
        return (slider, valTxt);
    }

    static void AddComboRow(StackPanel parent, string label, string[] options, string current, Action<string> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("118,*"), Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "ss-label" } });
        var cmb = new ComboBox
        {
            ItemsSource = options,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        int idx = Array.FindIndex(options, o => string.Equals(o, current, StringComparison.OrdinalIgnoreCase));
        cmb.SelectedIndex = idx >= 0 ? idx : 0;
        cmb.SelectionChanged += (_, _) =>
        {
            if (cmb.SelectedItem is string s) onChanged(s);
        };
        Grid.SetColumn(cmb, 1);
        row.Children.Add(cmb);
        parent.Children.Add(row);
    }
}
