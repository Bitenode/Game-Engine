using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Editor;
using Game_Engine.Core.Extensibility;
using Game_Engine.Core.Input;
using Game_Engine.Core.Audio;
using Game_Engine.Core.Physics;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Docking;
using Game_Engine.Views;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Game_Engine;

public partial class MainWindow : Window
{
    private enum UnsavedChoice { Save, DontSave, Cancel }

    private bool _closingAfterUnsavedOk;
    private IBrush? _windowBgBeforePlay;
    private DockManager? _dock;
    private Border? _prefabStageBanner;
    private TextBlock? _prefabStageLabel;
    private readonly DispatcherTimer _autosaveTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _autosaveMissingPathLogged;
    private readonly DispatcherTimer _surfaceBakeTimer = new() { Interval = TimeSpan.FromSeconds(0.5) };

    // Tracks how many of each tab we’ve created (for numbering)
    private readonly Dictionary<string, int> _counts = new();

    // Map panel type -> (Base title, default region, factory)
    private Dictionary<Type, (string Base, DockRegion Region, Func<Control> Factory)> _registry = null!;

    private readonly List<Type> _extensionPanelTypes = new();

    public MainWindow()
    {
        InitializeComponent();

        Opened += (_, __) => EditorJobScheduler.AttachDispatcher(Dispatcher.UIThread);

        _dock = new DockManager(LeftTabs, CenterTabs, CenterGameTabs, RightTabs, BottomLeftTabs, BottomTabs);
        _dock.CanClosePanel = ConfirmPanelCloseAsync;

        // Register panels
        _registry = new()
        {
            [typeof(HierarchyPanel)] = ("Hierarchy", DockRegion.Left, () => new HierarchyPanel()),
            [typeof(ScenePanel)] = ("Scene", DockRegion.Center, () => new ScenePanel()),
            [typeof(InspectorPanel)] = ("Inspector", DockRegion.Right, () => new InspectorPanel()),
            [typeof(ProjectPanel)] = ("Project", DockRegion.BottomLeft, () => new ProjectPanel()),
            [typeof(ConsolePanel)] = ("Console", DockRegion.Bottom, () => new ConsolePanel()),
            [typeof(GamePanel)] = ("Game", DockRegion.CenterSecondary, () => new GamePanel()),
            [typeof(AnimationPanel)] = ("Animation", DockRegion.Bottom, () => new AnimationPanel()),
            [typeof(TimelineSequencerPanel)] = ("Timeline", DockRegion.Bottom, () => new TimelineSequencerPanel()),
            [typeof(ProfilerPanel)] = ("Profiler", DockRegion.Bottom, () => new ProfilerPanel()),
            [typeof(ShaderEditorPanel)] = ("Shader Editor", DockRegion.Center, () => new ShaderEditorPanel()),
            [typeof(BiomeGraphPanel)] = ("Biome Graph", DockRegion.Center, () => new BiomeGraphPanel()),
            [typeof(SolarSystemCreatorPanel)] = ("Solar System", DockRegion.Center, () => new SolarSystemCreatorPanel()),
            [typeof(PrimitiveBuilderPanel)] = ("Block Builder", DockRegion.Center, () => new PrimitiveBuilderPanel()),
            [typeof(BlueprintGraphPanel)] = ("Blueprint", DockRegion.Center, () => new BlueprintGraphPanel()),
            [typeof(ExtensionsStatusPanel)] = ("Extensions", DockRegion.Right, () => new ExtensionsStatusPanel()),
        };

        // Defaults
        _counts.Clear();
        AddInitialPanels();

        // Context menus for initial tabs
        AddTabMenus(LeftTabs);
        AddTabMenus(CenterTabs);
        AddTabMenus(CenterGameTabs);
        AddTabMenus(RightTabs);
        AddTabMenus(BottomLeftTabs);
        AddTabMenus(BottomTabs);


        // Window ▸ Reset Layout
        if (this.FindControl<MenuItem>("ResetLayoutMenu") is { } reset)
            reset.Click += (_, __) => ResetLayout();

        if (this.FindControl<MenuItem>("LayoutSave1") is { } ls1) ls1.Click += (_, __) => SaveLayoutPreset(1);
        if (this.FindControl<MenuItem>("LayoutSave2") is { } ls2) ls2.Click += (_, __) => SaveLayoutPreset(2);
        if (this.FindControl<MenuItem>("LayoutSave3") is { } ls3) ls3.Click += (_, __) => SaveLayoutPreset(3);
        if (this.FindControl<MenuItem>("LayoutLoad1") is { } ll1) ll1.Click += (_, __) => LoadLayoutPreset(1);
        if (this.FindControl<MenuItem>("LayoutLoad2") is { } ll2) ll2.Click += (_, __) => LoadLayoutPreset(2);
        if (this.FindControl<MenuItem>("LayoutLoad3") is { } ll3) ll3.Click += (_, __) => LoadLayoutPreset(3);

        // Window ▸ New …
        void BindNew(string name, Type t, DockRegion r)
        {
            if (this.FindControl<MenuItem>(name) is { } mi)
                mi.Click += (_, __) => AddPanel(t, r);
        }
        BindNew("NewSceneTab", typeof(ScenePanel), DockRegion.Center);
        BindNew("NewInspectorTab", typeof(InspectorPanel), DockRegion.Right);
        BindNew("NewHierarchyTab", typeof(HierarchyPanel), DockRegion.Left);
        BindNew("NewProjectTab", typeof(ProjectPanel), DockRegion.BottomLeft);
        BindNew("NewConsoleTab", typeof(ConsolePanel), DockRegion.Bottom);
        BindNew("NewAnimationTab", typeof(AnimationPanel), DockRegion.Bottom);
        BindNew("NewTimelineTab", typeof(TimelineSequencerPanel), DockRegion.Bottom);
        BindNew("NewGameTab", typeof(GamePanel), DockRegion.CenterSecondary);
        BindNew("NewProfilerTab", typeof(ProfilerPanel), DockRegion.Bottom);
        BindNew("NewShaderEditorTab", typeof(ShaderEditorPanel), DockRegion.Center);
        BindNew("NewBiomeGraphTab", typeof(BiomeGraphPanel), DockRegion.Center);
        if (this.FindControl<MenuItem>("NewSolarSystemTab") is { } solarMenu)
            solarMenu.Click += (_, __) => OpenSolarSystemCreator();
        if (this.FindControl<MenuItem>("NewPrimitiveBuilderTab") is { } blockMenu)
            blockMenu.Click += (_, __) => OpenPrimitiveBuilder();
        BindNew("NewBlueprintTab", typeof(BlueprintGraphPanel), DockRegion.Center);
        BindNew("NewExtensionsStatusTab", typeof(ExtensionsStatusPanel), DockRegion.Right);

        if (this.FindControl<MenuItem>("InputRemappingMenu") is { } settings)
            settings.Click += async (_, __) => await InputRemappingAsync();

        if (this.FindControl<MenuItem>("PhysicsLayersMenu") is { } physLayers)
            physLayers.Click += (_, __) => new PhysicsLayersWindow().Show(this);

        if (this.FindControl<MenuItem>("QualitySettingsMenu") is { } qualityMenu)
            qualityMenu.Click += (_, __) => new QualitySettingsWindow().Show(this);

        if (this.FindControl<MenuItem>("AudioMixerMenu") is { } mixerMenu)
            mixerMenu.Click += (_, __) => new AudioMixerWindow().Show(this);

        if (this.FindControl<MenuItem>("BakeNavMeshMenu") is { } bakeNav)
            bakeNav.Click += (_, __) =>
            {
                NavMesh.BakeFromScene();
                SceneService.RequestFrame();
            };

        if (this.FindControl<MenuItem>("MI_Guide") is { } guideItem)
            guideItem.Click += (_, __) => EditorGuideWindow.ShowOrActivate(this);

        if (this.FindControl<MenuItem>("MI_About") is { } aboutItem)
            aboutItem.Click += (_, __) => ShowAboutDialogAsync();

        if (this.FindControl<MenuItem>("MI_ClearConsoleOnPlay") is { } ccPlay)
        {
            ccPlay.IsChecked = EditorSettings.ClearConsoleOnPlay;
            ccPlay.Click += (_, __) =>
            {
                EditorSettings.ClearConsoleOnPlay = ccPlay.IsChecked == true;
                EditorSettings.Save();
            };
        }

        if (this.FindControl<MenuItem>("MI_ScriptLineNumbers") is { } ln)
        {
            ln.IsChecked = EditorSettings.ScriptEditorShowLineNumbers;
            ln.Click += (_, __) =>
            {
                EditorSettings.ScriptEditorShowLineNumbers = ln.IsChecked == true;
                EditorSettings.Save();
            };
        }

        if (this.FindControl<MenuItem>("MI_ScriptWordWrap") is { } ww)
        {
            ww.IsChecked = EditorSettings.ScriptEditorWordWrap;
            ww.Click += (_, __) =>
            {
                EditorSettings.ScriptEditorWordWrap = ww.IsChecked == true;
                EditorSettings.Save();
            };
        }

        Game_Engine.Views.GameView.AnyPlayingStateChanged += OnGlobalPlayStateChanged;

        // ----- Project menu (items are named in XAML) -----
        MI_NewProject.Click += OnNewProject;
        MI_OpenProject.Click += OnOpenProject;
        MI_WelcomeHub.Click += (_, __) => _ = ShowWelcomeHubAsync();
        MI_BuildSettings.Click += (_, __) => _ = OpenBuildSettingsAsync();
        MI_ValidateProject.Click += (_, __) => RunProjectValidation();
        MI_AutosaveEnabled.Click += (_, __) => ToggleAutosave();
        MI_Autosave1.Click += (_, __) => SetAutosaveInterval(1);
        MI_Autosave5.Click += (_, __) => SetAutosaveInterval(5);
        MI_Autosave10.Click += (_, __) => SetAutosaveInterval(10);
        MI_CloseProject.Click += async (_, __) =>
        {
            if (!await EnsureSafeToLoseUnsavedSceneAsync()) return;
            ProjectService.Close();
            RefreshProjectUI();

            // Remove all extension menus + instances, then rebuild top bar to only Project/Window.
            ExtensionService.Clear();
            RebuildExtensionMenus();
        };
        MI_RevealInExplorer.Click += (_, __) => RevealInExplorer();

        // Project lifecycle → refresh title/enablement
        ProjectService.ProjectOpened += RefreshProjectUI;
        ProjectService.ProjectClosed += RefreshProjectUI;
        ProjectService.Changed += RefreshProjectUI;
        ProjectService.ProjectOpened += TryRestoreProjectDockLayout;
        Closing += OnMainWindowClosing;
        Closing += (_, e) =>
        {
            if (e.Cancel) return;
            SaveProjectDockLayout();
            CaptureWindowLayoutSettings();
        };
        RestoreWindowLayoutSettings();
        UndoService.MaxHistory = EditorSettings.UndoHistoryLimit;
        WireEditorMenus();
        InstallPrefabStageBanner();
        PrefabStage.StageChanged += UpdatePrefabStageUI;
        Closed += (_, __) =>
        {
            _closingAfterUnsavedOk = false;
            PrefabStage.StageChanged -= UpdatePrefabStageUI;
            _surfaceBakeTimer.Stop();
            ShaderHotReloader.Stop();
        };
        _surfaceBakeTimer.Tick += (_, __) => UpdateSurfaceBakePill();
        _surfaceBakeTimer.Start();
        ShaderHotReloader.Start();
        SceneService.DirtyStateChanged += _ => UpdateEditorWindowTitle();

        // --- Edit menu Undo/Redo wiring ---
        if (this.FindControl<MenuItem>("MI_EditUndo") is { } miUndo)
            miUndo.Click += (_, __) => UndoService.Undo();
        if (this.FindControl<MenuItem>("MI_EditRedo") is { } miRedo)
            miRedo.Click += (_, __) => UndoService.Redo();
        UndoService.Changed += UpdateUndoRedoMenuItems;
        UpdateUndoRedoMenuItems();

        // --- Extensions + Menus wiring ---

        RegisterEditorCommands();
        AddHandler(KeyDownEvent, OnEditorShortcutKeyDown, RoutingStrategies.Tunnel);

        // Seal built-in commands once (so extension commands can be cleared safely)
        CommandRegistry.SealBuiltins();

        // Subscribe exactly once to extension changes → rebuild menu bar
        ExtensionService.Changed -= OnExtensionsChanged;
        ExtensionService.Changed += OnExtensionsChanged;

        // Initial populate: AppDomain-only when no project; with a project, EditorScripts folder wins
        ExtensionService.RefreshForCurrentProject();
        EditorShortcutBindings.ReloadForCurrentProject();
        AudioMixer.EnsureProjectHooks();
        AudioMixer.TryLoadFromProject();

        // Also build once now so the bar is correct even if no extensions are found
        RebuildExtensionMenus();

        // Keep menus in sync when a project opens/closes (event will rebuild)
        ProjectService.ProjectOpened += () =>
        {
            EditorShortcutBindings.ReloadForCurrentProject();
            ExtensionService.RefreshForCurrentProject();
            Input.ResetToEngineDefaults();
            Input.TryLoadBindingsFromProject();
            PhysicsLayers.EnsureProjectHooks();
            PhysicsLayers.TryLoadFromProject();
            AudioMixer.EnsureProjectHooks();
            AudioMixer.TryLoadFromProject();
        };
        ProjectService.ProjectClosed += () =>
        {
            EditorShortcutBindings.ReloadForCurrentProject();
            ExtensionService.RefreshForCurrentProject();
            Input.ResetToEngineDefaults();
            PhysicsLayers.ResetToDefaults();
            AudioMixer.ResetToDefaults();
        };

        // Final: window title etc.
        RefreshProjectUI();
        RebuildRecentProjectsMenu();
        _autosaveTimer.Tick += async (_, __) => await TryAutosaveTickAsync();
        _autosaveTimer.Start();

        Opened += OnFirstOpenedForWelcomeHub;
    }

    private async void OnFirstOpenedForWelcomeHub(object? sender, EventArgs e)
    {
        Opened -= OnFirstOpenedForWelcomeHub;
        if (!EditorSettings.ShowWelcomeDialogOnStartup) return;
        var w = new WelcomeWindow(this);
        await w.ShowDialog(this);
    }

    /// <summary>Opens the project hub modal (Project menu). Does not change the auto-show setting.</summary>
    public async Task ShowWelcomeHubAsync()
    {
        var w = new WelcomeWindow(this);
        await w.ShowDialog(this);
    }

    private void RegisterEditorCommands()
    {
        bool HasProject() => ProjectService.Current is not null;

        CommandRegistry.Register("editor.guide", "Help: Guide", () => EditorGuideWindow.ShowOrActivate(this), () => true);
        CommandRegistry.Register("editor.commandPalette", "Editor: Command Palette", ShowCommandPalette, () => true);
        CommandRegistry.Register("editor.quickOpen", "Editor: Quick Open", ShowQuickOpen, HasProject);

        CommandRegistry.Register("editor.tab.scene", "Window: New Scene View Tab", () => AddPanel(typeof(ScenePanel)));
        CommandRegistry.Register("editor.tab.game", "Window: New Game View Tab", () => AddPanel(typeof(GamePanel), DockRegion.CenterSecondary));
        CommandRegistry.Register("editor.tab.inspector", "Window: New Inspector Tab", () => AddPanel(typeof(InspectorPanel)));
        CommandRegistry.Register("editor.tab.hierarchy", "Window: New Hierarchy Tab", () => AddPanel(typeof(HierarchyPanel)));
        CommandRegistry.Register("editor.tab.project", "Window: New Project Tab", () => AddPanel(typeof(ProjectPanel)));
        CommandRegistry.Register("editor.tab.console", "Window: New Console Tab", () => AddPanel(typeof(ConsolePanel)));
        CommandRegistry.Register("editor.tab.animation", "Window: New Animation Tab", () => AddPanel(typeof(AnimationPanel)));
        CommandRegistry.Register("editor.tab.timeline", "Window: New Timeline Tab", () => AddPanel(typeof(TimelineSequencerPanel)));
        CommandRegistry.Register("editor.tab.profiler", "Window: New Profiler Tab", () => AddPanel(typeof(ProfilerPanel)));
        CommandRegistry.Register("editor.tab.shader", "Window: New Shader Editor Tab", () => AddPanel(typeof(ShaderEditorPanel)));
        CommandRegistry.Register("editor.tab.biome", "Window: New Biome Graph Tab", () => AddPanel(typeof(BiomeGraphPanel)));
        CommandRegistry.Register("editor.tab.solarSystem", "Window: Solar System Creator", OpenSolarSystemCreator);
        CommandRegistry.Register("editor.tab.blockBuilder", "Window: Block Studio & 3D Structure Builder", OpenPrimitiveBuilder);
        CommandRegistry.Register("editor.tab.blueprint", "Window: New Blueprint Tab", () => AddPanel(typeof(BlueprintGraphPanel)));
        CommandRegistry.Register("editor.tab.extensionsStatus", "Window: New Extensions Status Tab", () => AddPanel(typeof(ExtensionsStatusPanel)));

        CommandRegistry.Register("editor.layout.reset", "Window: Reset Layout", () => ResetLayout());

        CommandRegistry.Register("editor.project.saveScene", "Project: Save Scene", () => _ = SaveSceneAsync(false), HasProject);
        CommandRegistry.Register("editor.project.emptyScene", "Project: Empty Scene…", () => _ = CreateEmptySceneFromPaletteAsync(), HasProject);
        CommandRegistry.Register("editor.project.loadScene", "Project: Load Scene…", () => _ = PromptLoadSceneAsync(), HasProject);
        CommandRegistry.Register("editor.project.revealExplorer", "Project: Reveal in Explorer", RevealInExplorer, HasProject);
        CommandRegistry.Register("editor.project.trust", "Project: Trust Project (leave Restricted Mode)", () => _ = TrustCurrentProjectAsync(), () => HasProject() && ProjectTrust.IsRestricted);
        CommandRegistry.Register("editor.project.buildSettings", "Project: Build Settings…", () => _ = OpenBuildSettingsAsync(), HasProject);
        CommandRegistry.Register("editor.project.validate", "Project: Validate Project", RunProjectValidation, HasProject);
        CommandRegistry.Register("editor.project.new", "Project: New Project…", () => OnNewProject(this, new RoutedEventArgs()));
        CommandRegistry.Register("editor.project.open", "Project: Open Project…", () => OnOpenProject(this, new RoutedEventArgs()));
        CommandRegistry.Register("editor.project.welcomeHub", "Project: Project hub…", () => _ = ShowWelcomeHubAsync(), () => true);
        CommandRegistry.Register("editor.project.close", "Project: Close Project", () => _ = CloseProjectFromPaletteAsync(), HasProject);

        CommandRegistry.Register("editor.settings.input", "Settings: Input Remapping…", () => _ = InputRemappingAsync());

        CommandRegistry.Register("editor.scripts.compile", "Scripts: Compile and Reload Extensions", () => _ = CompileScriptsFromPaletteAsync(), HasProject);
        CommandRegistry.Register("editor.revealInProject", "Project: Reveal Selection in Project Panel", RevealInProjectForSelection, HasProject);
        CommandRegistry.Register("editor.game.togglePlay", "Game: Toggle Play / Stop", TogglePlayStopShortcut, HasProject);
        CommandRegistry.Register("editor.edit.undo", "Edit: Undo", UndoService.Undo, () => UndoService.CanUndo);
        CommandRegistry.Register("editor.edit.redo", "Edit: Redo", UndoService.Redo, () => UndoService.CanRedo);

        bool HasSelection() => SelectionService.Selected.Count > 0;
        CommandRegistry.Register("editor.project.saveSceneAs", "Project: Save Scene As…", () => _ = SaveSceneAsync(forceSaveAsDialog: true), HasProject);
        CommandRegistry.Register("editor.game.pause", "Game: Pause / Resume", TogglePauseFirstGamePanel, HasProject);
        CommandRegistry.Register("editor.game.step", "Game: Step Frame", StepFirstGamePanel, HasProject);
        CommandRegistry.Register("editor.edit.cut", "Edit: Cut", () => { SceneEditOps.Cut(SelectionService.Selected); }, HasSelection);
        CommandRegistry.Register("editor.edit.copy", "Edit: Copy", () => { SceneEditOps.Copy(SelectionService.Selected); }, HasSelection);
        CommandRegistry.Register("editor.edit.paste", "Edit: Paste", () => { SceneEditOps.Paste(); }, () => SceneEditOps.HasClipboard);
        CommandRegistry.Register("editor.edit.duplicate", "Edit: Duplicate", () => { SceneEditOps.Duplicate(SelectionService.Selected); }, HasSelection);
        CommandRegistry.Register("editor.edit.delete", "Edit: Delete", () => SceneEditOps.Delete(SelectionService.Selected), HasSelection);
        CommandRegistry.Register("editor.edit.selectAll", "Edit: Select All", SceneEditOps.SelectAll, () => SceneService.Root.Count > 0);
        CommandRegistry.Register("editor.edit.frameSelected", "Edit: Frame Selected", () => SelectionService.RequestFrame(SelectionService.Current), () => SelectionService.Current != null);
        CommandRegistry.Register("editor.preferences", "Edit: Preferences…", () => _ = PreferencesWindow.ShowAsync(this));
        CommandRegistry.Register("editor.assets.refresh", "Assets: Refresh", () => FindProjectPanel()?.RefreshFromDisk(), HasProject);
        CommandRegistry.Register("editor.prefab.save", "Prefab Stage: Save Prefab", () => PrefabStage.Save(), () => PrefabStage.IsOpen);
        CommandRegistry.Register("editor.prefab.exitSave", "Prefab Stage: Save and Exit", () => PrefabStage.Close(saveFirst: true), () => PrefabStage.IsOpen);
        CommandRegistry.Register("editor.prefab.exit", "Prefab Stage: Exit Without Saving", () => PrefabStage.Close(saveFirst: false), () => PrefabStage.IsOpen);
    }

    private void WireEditorMenus()
    {
        ConsoleLogStore.EnsureHooked();
        EngineEventTargetTracker.Install();
        ConsoleLogStore.ErrorPauseHandler = item =>
        {
            bool paused = false;
            foreach (var p in EnumerateGamePanels())
            {
                if (p.State != GamePanel.GameState.Playing) continue;
                p.State = GamePanel.GameState.Paused;
                paused = true;
            }
            if (paused) Log.Warning("[Console] Error Pause: Play paused on an error (Ctrl+Shift+P resumes).");
        };

        void On(MenuItem? mi, Action action)
        {
            if (mi != null) mi.Click += (_, __) => action();
        }

        On(MI_NewScene, () => _ = CreateEmptySceneFromPaletteAsync());
        On(MI_SaveSceneAs, () => _ = SaveSceneAsync(forceSaveAsDialog: true));

        On(MI_EditCut, () => SceneEditOps.Cut(SelectionService.Selected));
        On(MI_EditCopy, () => SceneEditOps.Copy(SelectionService.Selected));
        On(MI_EditPaste, () => SceneEditOps.Paste());
        On(MI_EditDuplicate, () => SceneEditOps.Duplicate(SelectionService.Selected));
        On(MI_EditDelete, () => SceneEditOps.Delete(SelectionService.Selected));
        On(MI_EditSelectAll, SceneEditOps.SelectAll);
        On(MI_EditFrame, () => { if (SelectionService.Current is { } go) SelectionService.RequestFrame(go); });
        On(MI_EditPlay, TogglePlayStopShortcut);
        On(MI_EditPause, TogglePauseFirstGamePanel);
        On(MI_EditStep, StepFirstGamePanel);
        On(MI_Preferences, () => _ = PreferencesWindow.ShowAsync(this));
        PreferencesWindow.Applied += RefreshProjectUI;
        ProjectPanel.ScriptsChangedOnDisk += files => _ = RecompileChangedScriptsAsync();

        ProjectPanel? Project()
        {
            var panel = FindProjectPanel();
            if (panel == null) Log.Warning("[Editor] Open a Project panel first (Window → New Project Tab).");
            return panel;
        }
        On(MI_AssetCreateFolder, () => _ = Project()?.CreateFolderAsync());
        On(MI_AssetCreateScript, () => _ = Project()?.CreateScriptAsync());
        On(MI_AssetCreateMaterial, () => _ = Project()?.CreateMaterialAsync());
        On(MI_AssetImport, () => _ = Project()?.ImportFilesAsync());
        On(MI_AssetReveal, () => Project()?.RevealSelectedOrAssets());
        On(MI_AssetRefresh, () => Project()?.RefreshFromDisk());
        MI_AssetsRoot.SubmenuOpened += (_, __) =>
        {
            bool has = ProjectService.Current is not null;
            foreach (var mi in new[] { MI_AssetCreateFolder, MI_AssetCreateScript, MI_AssetCreateMaterial, MI_AssetImport, MI_AssetReveal, MI_AssetRefresh })
                mi.IsEnabled = has;
        };

        MI_EditRoot.SubmenuOpened += (_, __) =>
        {
            bool sel = SelectionService.Selected.Count > 0;
            MI_EditCut.IsEnabled = sel;
            MI_EditCopy.IsEnabled = sel;
            MI_EditDuplicate.IsEnabled = sel;
            MI_EditDelete.IsEnabled = sel;
            MI_EditFrame.IsEnabled = SelectionService.Current != null;
            MI_EditPaste.IsEnabled = SceneEditOps.HasClipboard;
            bool proj = ProjectService.Current is not null;
            MI_EditPlay.IsEnabled = proj;
            MI_EditPause.IsEnabled = proj;
            MI_EditStep.IsEnabled = proj;
        };

        On(MI_GoEmptyChild, () => SceneEditOps.CreatePreset("Empty", SelectionService.Current));
        void WirePresets(ItemsControl parent)
        {
            foreach (var item in parent.Items)
            {
                if (item is not MenuItem mi) continue;
                if (mi.Tag is string kind && kind.Length > 0)
                    mi.Click += (_, __) => SceneEditOps.CreatePreset(kind, null);
                else if (mi.Items.Count > 0)
                    WirePresets(mi);
            }
        }
        WirePresets(MI_GameObjectRoot);
    }

    private void UpdateUndoRedoMenuItems()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateUndoRedoMenuItems);
            return;
        }

        if (this.FindControl<MenuItem>("MI_EditUndo") is { } miUndo)
        {
            miUndo.IsEnabled = UndoService.CanUndo;
            miUndo.Header = UndoService.CanUndo && !string.IsNullOrWhiteSpace(UndoService.UndoLabel)
                ? $"_Undo {UndoService.UndoLabel}"
                : "_Undo";
        }
        if (this.FindControl<MenuItem>("MI_EditRedo") is { } miRedo)
        {
            miRedo.IsEnabled = UndoService.CanRedo;
            miRedo.Header = UndoService.CanRedo && !string.IsNullOrWhiteSpace(UndoService.RedoLabel)
                ? $"_Redo {UndoService.RedoLabel}"
                : "_Redo";
        }
    }

    private void OnGlobalPlayStateChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnGlobalPlayStateChanged);
            return;
        }

        var playing = Game_Engine.Views.GameView.IsAnyViewPlaying;
        if (playing)
        {
            if (_windowBgBeforePlay == null)
                _windowBgBeforePlay = Background;
            Background = new SolidColorBrush(Color.Parse("#3A2828"));
            if (EditorSettings.ClearConsoleOnPlay)
                ConsolePanel.ClearAllPanels();
        }
        else
        {
            Background = _windowBgBeforePlay;
            _windowBgBeforePlay = null;
        }

        RefreshProjectUI();
    }

    private void OnTopBarBlockBuilder_Click(object? sender, RoutedEventArgs e)
        => OpenPrimitiveBuilder();

    /// <summary>Focus an existing Block Studio &amp; 3D Builder window/tab or open a new floating one.</summary>
    public void OpenPrimitiveBuilder()
    {
        if (_dock != null)
        {
            foreach (var f in _dock.FloatingPanels)
            {
                if (f.Content is PrimitiveBuilderPanel)
                {
                    f.Window.Activate();
                    return;
                }
            }
        }

        PrimitiveBuilderPanel? docked = null;
        foreach (DockRegion region in Enum.GetValues<DockRegion>())
        {
            var tc = HostOf(region);
            foreach (var obj in tc.Items)
            {
                if (obj is TabItem ti && ti.Content is PrimitiveBuilderPanel match)
                {
                    docked = match;
                    break;
                }
            }
            if (docked != null) break;
        }

        Control panel = docked ?? AddPanel(typeof(PrimitiveBuilderPanel), DockRegion.Center);
        if (_dock != null)
        {
            var size = new Size(1320, 800);
            var pos = new PixelPoint(Position.X + 70, Position.Y + 50);
            _dock.Float(panel, pos, size);
        }
    }

    private void OnTopBarSolarSystem_Click(object? sender, RoutedEventArgs e)
        => OpenSolarSystemCreator();

    /// <summary>Focus an existing Solar System Creator window/tab or open a new floating one.</summary>
    public void OpenSolarSystemCreator()
    {
        if (_dock != null)
        {
            foreach (var f in _dock.FloatingPanels)
            {
                if (f.Content is SolarSystemCreatorPanel)
                {
                    f.Window.Activate();
                    return;
                }
            }
        }

        SolarSystemCreatorPanel? docked = null;
        foreach (DockRegion region in Enum.GetValues<DockRegion>())
        {
            var tc = HostOf(region);
            foreach (var obj in tc.Items)
            {
                if (obj is TabItem ti && ti.Content is SolarSystemCreatorPanel match)
                {
                    docked = match;
                    break;
                }
            }
            if (docked != null) break;
        }

        Control panel = docked ?? AddPanel(typeof(SolarSystemCreatorPanel), DockRegion.Center);
        if (_dock != null)
        {
            var size = new Size(1280, 780);
            var pos = new PixelPoint(Position.X + 80, Position.Y + 60);
            _dock.Float(panel, pos, size);
        }
    }

    private void OnTopBarGuide_Click(object? sender, RoutedEventArgs e)
        => EditorGuideWindow.ShowOrActivate(this);

    private void OnTopBarBuild_Click(object? sender, RoutedEventArgs e)
    {
        _ = OpenBuildSettingsAsync();
    }

    /// <summary>Progress of planet surface bakes. A bake runs in the background for minutes with nothing else to show for it.</summary>
    private void UpdateSurfaceBakePill()
    {
        var active = Game_Engine.Core.Planet.PlanetSurfaceBakeJob.GetActive();
        var text = Game_Engine.Core.Planet.PlanetSurfaceBakeJob.Describe(active);
        SurfaceBakePill.IsVisible = text is not null;
        if (text is null || text == SurfaceBakeText.Text)
            return;

        SurfaceBakeText.Text = text;
        SurfaceBakeBar.IsIndeterminate = active[0].Phase != Game_Engine.Core.Planet.PlanetBakePhase.Baking;
        SurfaceBakeBar.Value = active[0].Fraction * 100;
        ToolTip.SetTip(SurfaceBakePill,
            "Working out the detailed height and biome map of the planet.\n"
            + "Until it is done, terrain refines slowly, so plants arrive late, and waterfalls stay off.\n"
            + "It keeps going through Play and Stop, and carries on after a restart.");
    }
    private void UpdateEditorWindowTitle()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateEditorWindowTitle);
            return;
        }

        var playing = Game_Engine.Views.GameView.IsAnyViewPlaying;
        var project = ProjectService.Current;
        var dirty = SceneService.IsDirty && project is not null;
        var core = project is { } p
            ? $"{p.Name} — {ProjectService.EngineDisplayName}"
            : ProjectService.EngineDisplayName;
        var prefix = playing ? "▶ " : "";
        var dirtyMark = dirty ? "* " : "";
        var prefabMark = PrefabStage.IsOpen ? $"[Prefab: {PrefabStage.CurrentPrefabName}] " : "";
        Title = $"{prefix}{dirtyMark}{prefabMark}{core}";

        // Sync top-bar Project / Status pill
        if (ProjectStatusText is not null)
        {
            ProjectStatusText.Text = PrefabStage.IsOpen
                ? $"Prefab: {PrefabStage.CurrentPrefabName}"
                : project is { } active
                    ? (dirty ? $"{active.Name} •" : active.Name)
                    : "No Project";
        }
        if (ProjectStatusDot is not null)
        {
            if (playing)
                ProjectStatusDot.Fill = new SolidColorBrush(Color.Parse("#2E7D32"));
            else if (dirty)
                ProjectStatusDot.Fill = new SolidColorBrush(Color.Parse("#D97706"));
            else if (project is not null)
                ProjectStatusDot.Fill = new SolidColorBrush(Color.Parse("#2563EB"));
            else
                ProjectStatusDot.ClearValue(Avalonia.Controls.Shapes.Shape.FillProperty);
        }
        if (PlayModeBadge is not null)
            PlayModeBadge.IsVisible = playing;
        if (TopBarBuildButton is not null)
            TopBarBuildButton.IsEnabled = project is not null;
    }

    private void TogglePlayStopShortcut() => TryToggleFirstGamePanelPlay();

    private GamePanel? ActiveGamePanel()
        => EnumerateGamePanels().FirstOrDefault(p => p.State != GamePanel.GameState.Stopped);

    private void TogglePauseFirstGamePanel() => ActiveGamePanel()?.RequestPauseToggle();

    private void StepFirstGamePanel() => ActiveGamePanel()?.RequestStep();

    /// <summary>Stops all playing Game panels, or starts play on the first Game panel in dock order.</summary>
    private void TryToggleFirstGamePanelPlay()
    {
        if (ProjectService.Current is null) return;
        var panels = EnumerateGamePanels().ToList();
        if (panels.Count == 0) return;

        if (Game_Engine.Views.GameView.IsAnyViewPlaying)
        {
            foreach (var p in panels)
            {
                if (p.State != GamePanel.GameState.Stopped)
                    p.State = GamePanel.GameState.Stopped;
            }
            return;
        }

        panels[0].RequestPlay();
    }

    private IEnumerable<GamePanel> EnumerateGamePanels()
    {
        foreach (var gp in GamePanelsIn(LeftTabs)) yield return gp;
        foreach (var gp in GamePanelsIn(CenterTabs)) yield return gp;
        foreach (var gp in GamePanelsIn(CenterGameTabs)) yield return gp;
        foreach (var gp in GamePanelsIn(RightTabs)) yield return gp;
        foreach (var gp in GamePanelsIn(BottomLeftTabs)) yield return gp;
        foreach (var gp in GamePanelsIn(BottomTabs)) yield return gp;
    }

    private static IEnumerable<GamePanel> GamePanelsIn(TabControl tc)
    {
        foreach (var obj in tc.Items)
        {
            if (obj is TabItem { Content: GamePanel gp })
                yield return gp;
        }
    }

    private bool FocusInMainWindowTextEntry()
    {
        // In-game UIInputField (Server Host scene name, etc.) while Game View is playing.
        if (Game_Engine.Views.GameView.IsAnyViewPlaying
            && Game_Engine.Core.Component.UI.UIInputField.AnyFocused)
            return true;

        var top = TopLevel.GetTopLevel(this);
        if (top?.FocusManager?.GetFocusedElement() is not Control el)
            return false;
        for (var c = el; c != null; c = c.Parent as Control)
        {
            if (c is TextBox or NumericUpDown)
                return true;
        }
        return false;
    }

    private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closingAfterUnsavedOk) return;
        if (PrefabStage.IsOpen && !SceneService.IsDirty && !PrefabStage.ParentSceneDirty)
            PrefabStage.Close(saveFirst: false);
        bool sceneDirty = (SceneService.IsDirty || PrefabStage.ParentSceneDirty) && ProjectService.Current is not null;
        if (!sceneDirty && !UnsavedPanels().Any()) return;
        e.Cancel = true;
        _ = PromptCloseWithOptionalSaveAsync();
    }

    private IEnumerable<IUnsavedChangesPanel> UnsavedPanels()
        => _dock == null
            ? Enumerable.Empty<IUnsavedChangesPanel>()
            : _dock.AllContents.OfType<IUnsavedChangesPanel>().Where(p => p.HasUnsavedChanges).ToList();

    /// <summary>Save / Don't Save / Cancel for one panel's document. True when it is safe to close the panel.</summary>
    private async Task<bool> ConfirmPanelCloseAsync(Control content)
    {
        if (content is not IUnsavedChangesPanel p || !p.HasUnsavedChanges) return true;
        var choice = await ShowUnsavedChangesPromptAsync($"{p.UnsavedDocumentName} has unsaved changes.\nSave before closing?");
        if (choice == UnsavedChoice.Cancel) return false;
        if (choice == UnsavedChoice.DontSave) return true;
        return await p.SaveUnsavedChangesAsync();
    }

    private async Task PromptCloseWithOptionalSaveAsync()
    {
        foreach (var panel in UnsavedPanels())
        {
            if (panel is Control c && !await ConfirmPanelCloseAsync(c)) return;
        }
        if (!await EnsureSafeToLoseUnsavedSceneAsync()) return;
        _closingAfterUnsavedOk = true;
        try
        {
            Close();
        }
        catch
        {
            _closingAfterUnsavedOk = false;
        }
    }

    public void RevealInProjectForSelection()
    {
        var go = SelectionService.Current;
        if (go == null)
        {
            Log.Warning("Reveal in Project: nothing selected.");
            return;
        }

        string? rel = null;
        if (!string.IsNullOrWhiteSpace(go.PrefabPath))
            rel = go.PrefabPath;
        else
        {
            foreach (var b in go.Behaviors)
            {
                if (b is MeshFilter mf && !string.IsNullOrWhiteSpace(mf.ModelPath))
                {
                    rel = mf.ModelPath;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(rel))
        {
            Log.Warning("Reveal in Project: selection has no prefab path or mesh model path.");
            return;
        }

        if (FindProjectPanel()?.TryRevealPath(rel) != true)
            Log.Warning($"Reveal in Project: could not find '{rel}' in the project tree.");
        else
            Log.Info($"Project: revealed '{rel}'");
    }

    private ProjectPanel? FindProjectPanel()
    {
        foreach (DockRegion region in Enum.GetValues<DockRegion>())
        {
            var tc = HostOf(region);
            if (tc.SelectedItem is TabItem { Content: ProjectPanel selected })
                return selected;
            foreach (var obj in tc.Items)
                if (obj is TabItem { Content: ProjectPanel pp })
                    return pp;
        }
        return _dock?.AllContents.OfType<ProjectPanel>().FirstOrDefault();
    }

    // ---------- Window placement + splitter persistence ----------

    private IEnumerable<(string Key, Func<GridLength> Get, Action<GridLength> Set)> DockGridSlots()
    {
        if (this.FindControl<Avalonia.Controls.Grid>("MainDockGrid") is { } main)
        {
            foreach (int c in new[] { 0, 2, 4 })
            {
                var cd = main.ColumnDefinitions[c];
                yield return ($"MainDockGrid.C{c}", () => cd.Width, v => cd.Width = v);
            }
            foreach (int r in new[] { 0, 2 })
            {
                var rd = main.RowDefinitions[r];
                yield return ($"MainDockGrid.R{r}", () => rd.Height, v => rd.Height = v);
            }
        }
        if (this.FindControl<Avalonia.Controls.Grid>("CenterSplitGrid") is { } center)
        {
            foreach (int c in new[] { 0, 2 })
            {
                var cd = center.ColumnDefinitions[c];
                yield return ($"CenterSplitGrid.C{c}", () => cd.Width, v => cd.Width = v);
            }
        }
    }

    private void CaptureWindowLayoutSettings()
    {
        try
        {
            EditorSettings.MainWindowMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal)
            {
                EditorSettings.MainWindowX = Position.X;
                EditorSettings.MainWindowY = Position.Y;
                EditorSettings.MainWindowWidth = Bounds.Width;
                EditorSettings.MainWindowHeight = Bounds.Height;
            }
            foreach (var (key, get, _) in DockGridSlots())
                EditorSettings.DockGridLengths[key] = get().ToString();
            EditorSettings.Save();
        }
        catch { /* best effort */ }
    }

    private void RestoreWindowLayoutSettings()
    {
        try
        {
            if (EditorSettings.MainWindowWidth is > 400 and < 20000 && EditorSettings.MainWindowHeight is > 300 and < 20000)
            {
                Width = EditorSettings.MainWindowWidth.Value;
                Height = EditorSettings.MainWindowHeight.Value;
            }
            if (EditorSettings.MainWindowX is { } x && EditorSettings.MainWindowY is { } y)
            {
                var pt = new PixelPoint((int)x, (int)y);
                bool onScreen = Screens?.All.Any(s => s.WorkingArea.Contains(new PixelPoint(pt.X + 40, pt.Y + 20))) ?? false;
                if (onScreen)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Position = pt;
                }
            }
            if (EditorSettings.MainWindowMaximized)
                WindowState = WindowState.Maximized;

            foreach (var (key, _, set) in DockGridSlots())
            {
                if (!EditorSettings.DockGridLengths.TryGetValue(key, out var s)) continue;
                try
                {
                    var len = GridLength.Parse(s);
                    if (len.IsAbsolute && (len.Value < 40 || len.Value > 10000)) continue;
                    set(len);
                }
                catch { }
            }
        }
        catch { /* best effort */ }
    }

    private void SaveLayoutPreset(int slot)
    {
        var tabs = CaptureDockLayout();
        DockLayoutPresetStore.Save(slot, tabs);
        Log.Success($"Layout preset {slot} saved ({tabs.Count} tab(s)).");
    }

    private void LoadLayoutPreset(int slot)
    {
        var data = DockLayoutPresetStore.Load(slot);
        if (data == null || data.Count == 0)
        {
            Log.Warning($"Layout preset {slot} is empty or missing.");
            return;
        }
        RestoreDockLayout(data);
        Log.Info($"Layout preset {slot} loaded.");
    }

    private List<DockLayoutTabDto> CaptureDockLayout()
    {
        var list = new List<DockLayoutTabDto>();
        void Scan(DockRegion region, TabControl tc)
        {
            foreach (var obj in tc.Items)
            {
                if (obj is not TabItem tab || tab.Content is not Control c) continue;
                var tn = c.GetType().AssemblyQualifiedName ?? c.GetType().FullName ?? "";
                list.Add(new DockLayoutTabDto
                {
                    Region = region.ToString(),
                    TypeName = tn,
                    Header = tab.Header?.ToString() ?? "",
                    IsActive = ReferenceEquals(tc.SelectedItem, obj)
                });
            }
        }
        Scan(DockRegion.Left, LeftTabs);
        Scan(DockRegion.Center, CenterTabs);
        Scan(DockRegion.CenterSecondary, CenterGameTabs);
        Scan(DockRegion.Right, RightTabs);
        Scan(DockRegion.BottomLeft, BottomLeftTabs);
        Scan(DockRegion.Bottom, BottomTabs);
        if (_dock != null)
        {
            foreach (var (content, home, header, win) in _dock.FloatingPanels)
            {
                var t = content.GetType();
                list.Add(new DockLayoutTabDto
                {
                    Region = home.ToString(),
                    TypeName = t.AssemblyQualifiedName ?? t.FullName ?? "",
                    Header = header,
                    Floating = true,
                    FloatX = win.Position.X,
                    FloatY = win.Position.Y,
                    FloatWidth = win.Bounds.Width,
                    FloatHeight = win.Bounds.Height
                });
            }
        }
        return list;
    }

    private Type? ResolveDockPanelType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        var type = Type.GetType(typeName);
        if (type == null)
        {
            var comma = typeName.IndexOf(',');
            var simple = comma > 0 ? typeName[..comma].Trim() : typeName;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    type = asm.GetType(simple, false);
                    if (type != null) break;
                }
                catch { }
            }
        }
        return type != null && _registry.ContainsKey(type) ? type : null;
    }

    private void RestoreDockLayout(List<DockLayoutTabDto> tabs)
    {
        if (_dock is null) return;
        _dock.DockAllFloating();
        RestoreDockLayoutTabs(tabs);
        RestoreFloatingPanels(tabs);
    }

    private void RestoreFloatingPanels(List<DockLayoutTabDto> tabs)
    {
        if (_dock is null) return;
        var used = new HashSet<Control>();
        foreach (var t in tabs)
        {
            if (!t.Floating || !Enum.TryParse<DockRegion>(t.Region, out var region)) continue;
            var type = ResolveDockPanelType(t.TypeName);
            if (type == null) continue;
            Control? match = null;
            foreach (var obj in HostOf(region).Items.Cast<object>().Reverse())
            {
                if (obj is TabItem { Content: Control c } && c.GetType() == type && !used.Contains(c))
                {
                    match = c;
                    break;
                }
            }
            if (match == null) continue;
            used.Add(match);
            PixelPoint? pos = t.FloatX is { } fx && t.FloatY is { } fy ? new PixelPoint((int)fx, (int)fy) : null;
            Size? size = t.FloatWidth is { } fw && t.FloatHeight is { } fh ? new Size(fw, fh) : null;
            _dock.Float(match, pos, size);
        }
    }

    private void RestoreDockLayoutTabs(List<DockLayoutTabDto> tabs)
    {
        if (_dock is null) return;

        // Group valid desired tabs by DockRegion.
        var desiredByRegion = new Dictionary<DockRegion, List<(Type Type, DockLayoutTabDto Dto)>>();
        int totalValid = 0;
        foreach (var t in tabs)
        {
            if (!Enum.TryParse<DockRegion>(t.Region, out var region)) continue;
            var type = ResolveDockPanelType(t.TypeName);
            if (type == null) continue;
            if (!desiredByRegion.TryGetValue(region, out var list))
            {
                list = new List<(Type, DockLayoutTabDto)>();
                desiredByRegion[region] = list;
            }
            list.Add((type, t));
            totalValid++;
        }

        if (totalValid == 0) return;

        // Reconcile each region in-place so existing tabs (especially ScenePanel/GamePanel
        // with OpenGL contexts and compiled shaders) stay attached and are not torn down
        // and recreated when opening a project or loading a layout preset.
        foreach (DockRegion region in Enum.GetValues<DockRegion>())
        {
            var tc = HostOf(region);
            desiredByRegion.TryGetValue(region, out var desired);
            desired ??= new List<(Type, DockLayoutTabDto)>();

            var existing = new List<(TabItem Tab, Control Content, Type Type)>();
            foreach (var obj in tc.Items)
            {
                if (obj is TabItem tab && tab.Content is Control c)
                    existing.Add((tab, c, c.GetType()));
            }

            var keptExisting = new bool[existing.Count];
            var matchedDesired = new bool[desired.Count];

            // Match desired tabs 1-to-1 against already-open tabs in this same region.
            for (int d = 0; d < desired.Count; d++)
            {
                var desiredType = desired[d].Type;
                for (int e = 0; e < existing.Count; e++)
                {
                    if (!keptExisting[e] && existing[e].Type == desiredType)
                    {
                        keptExisting[e] = true;
                        matchedDesired[d] = true;
                        break;
                    }
                }
            }

            // Close tabs that are no longer in this region.
            for (int e = 0; e < existing.Count; e++)
            {
                if (!keptExisting[e])
                    _dock.Close(existing[e].Content);
            }

            // Add only the tabs that were not already present in this region.
            for (int d = 0; d < desired.Count; d++)
            {
                if (!matchedDesired[d])
                    AddPanel(desired[d].Type, region);
            }

            // Restore active tab selection for this region.
            foreach (var (_, dto) in desired)
            {
                if (dto.IsActive)
                {
                    TrySelectRestoredTab(dto);
                    break;
                }
            }
        }

        // Re-sync tab title counters with currently open tabs.
        _counts.Clear();
        foreach (DockRegion region in Enum.GetValues<DockRegion>())
        {
            foreach (var obj in HostOf(region).Items)
            {
                if (obj is TabItem { Content: Control c } && _registry.TryGetValue(c.GetType(), out var info))
                {
                    _counts.TryGetValue(info.Base, out var n);
                    _counts[info.Base] = n + 1;
                }
            }
        }
    }

    private void TrySelectRestoredTab(DockLayoutTabDto dto)
    {
        if (!dto.IsActive) return;
        if (!Enum.TryParse<DockRegion>(dto.Region, out var region)) return;
        var tc = TabControlForRegion(region);
        if (tc == null) return;

        // First try exact type + header match.
        TabItem? typeFallback = null;
        var resolvedType = ResolveDockPanelType(dto.TypeName);
        foreach (var obj in tc.Items)
        {
            if (obj is not TabItem tab || tab.Content is not Control c) continue;
            var tn = c.GetType().AssemblyQualifiedName ?? c.GetType().FullName ?? "";
            bool typeMatches = string.Equals(tn, dto.TypeName, StringComparison.Ordinal)
                || (resolvedType != null && c.GetType() == resolvedType);
            if (!typeMatches) continue;
            if (string.Equals(tab.Header?.ToString() ?? "", dto.Header ?? "", StringComparison.Ordinal))
            {
                tc.SelectedItem = obj;
                return;
            }
            typeFallback ??= tab;
        }
        if (typeFallback != null)
            tc.SelectedItem = typeFallback;
    }

    private TabControl? TabControlForRegion(DockRegion region) => region switch
    {
        DockRegion.Left => LeftTabs,
        DockRegion.Center => CenterTabs,
        DockRegion.CenterSecondary => CenterGameTabs,
        DockRegion.Right => RightTabs,
        DockRegion.BottomLeft => BottomLeftTabs,
        DockRegion.Bottom => BottomTabs,
        _ => null
    };

    private void SaveProjectDockLayout()
    {
        var p = ProjectService.Current;
        if (p == null) return;
        DockLayoutPresetStore.SaveForProject(p.RootPath, CaptureDockLayout());
    }

    private void TryRestoreProjectDockLayout()
    {
        var p = ProjectService.Current;
        if (p == null) return;
        var data = DockLayoutPresetStore.LoadForProject(p.RootPath);
        if (data == null || data.Count == 0) return;
        RestoreDockLayout(data);
    }

    private bool FocusInLocalUndoScope()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.FocusManager?.GetFocusedElement() is not Control el)
            return false;
        for (var c = el; c != null; c = c.Parent as Control)
        {
            if (c is TextBox or NumericUpDown or BiomeGraphPanel or BlueprintGraphPanel or ShaderEditorPanel
                or CodeEditorControl)
                return true;
        }
        return false;
    }

    private void OnEditorShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        // In-game text fields (Server Host scene name, etc.) must win over editor hotkeys.
        // Tunnel runs before Scene View, which otherwise eats F/L/X/Y/Z and Backspace.
        if (Game_Engine.Views.GameView.IsAnyViewPlaying
            && Game_Engine.Core.Component.UI.UIInputField.AnyFocused)
        {
            bool shiftKey = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var code = KeyMap.FromAvalonia(e.Key);
            Input.FeedKeyDown(code);
            Input.PushFieldEdit(code, shiftKey);
            e.Handled = true;
            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (e.Key == Key.F1 && !ctrl && !shift && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            EditorGuideWindow.ShowOrActivate(this);
            e.Handled = true;
            return;
        }

        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        // F5 only enters Play; while playing it belongs to the game (Ctrl+P stops).
        if (e.Key == Key.F5 && !ctrl && !shift && !alt)
        {
            if (Game_Engine.Views.GameView.IsAnyViewPlaying || FocusInMainWindowTextEntry()) return;
            TogglePlayStopShortcut();
            e.Handled = true;
            return;
        }

        if (!ctrl) return;

        if (e.Key == Key.P)
        {
            if (FocusInMainWindowTextEntry()) return;
            if (alt && !shift) StepFirstGamePanel();
            else if (shift && !alt) TogglePauseFirstGamePanel();
            else if (!shift && !alt) TogglePlayStopShortcut();
            else return;
            e.Handled = true;
            return;
        }

        if (!shift && !alt && e.Key == Key.O)
        {
            if (ProjectService.Current is null) return;
            ShowQuickOpen();
            e.Handled = true;
            return;
        }

        if (shift && !alt && e.Key == Key.A)
        {
            ShowCommandPalette();
            e.Handled = true;
            return;
        }

        if (shift && !alt && e.Key == Key.S)
        {
            if (ProjectService.Current is null || FocusInMainWindowTextEntry()) return;
            _ = SaveSceneAsync(forceSaveAsDialog: true);
            e.Handled = true;
            return;
        }

        if (!shift && !alt && e.Key == Key.N && ProjectService.Current is not null && !FocusInMainWindowTextEntry())
        {
            _ = CreateEmptySceneFromPaletteAsync();
            e.Handled = true;
            return;
        }

        if (!shift && e.Key == Key.Z)
        {
            if (FocusInLocalUndoScope()) return;
            if (UndoService.CanUndo)
                UndoService.Undo();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Y || (shift && e.Key == Key.Z))
        {
            if (FocusInLocalUndoScope()) return;
            if (UndoService.CanRedo)
                UndoService.Redo();
            e.Handled = true;
            return;
        }

        if (!shift && e.Key == Key.S)
        {
            if (ProjectService.Current is null || FocusInMainWindowTextEntry()) return;
            _ = SaveSceneAsync(forceSaveAsDialog: false);
            e.Handled = true;
            return;
        }

        if (shift && e.Key == Key.R)
        {
            if (ProjectService.Current is null || FocusInMainWindowTextEntry()) return;
            RevealInProjectForSelection();
            e.Handled = true;
            return;
        }

        if (EditorShortcutBindings.TryExecuteMatching(e, TryRunEditorCommandById))
            e.Handled = true;
    }

    private bool TryRunEditorCommandById(string id)
    {
        if (FocusInMainWindowTextEntry()) return false;
        var c = CommandRegistry.TryGet(id);
        if (c == null || !c.CanExecute()) return false;
        c.Execute();
        return true;
    }

    public void ShowCommandPalette()
    {
        var w = new EditorCommandPaletteWindow(EditorCommandPaletteWindow.SourcesFromRegistry());
        w.Show(this);
    }

    public void ShowQuickOpen()
    {
        if (ProjectService.Current is null) return;
        new EditorQuickOpenWindow(this).Show(this);
    }

    public Task OpenQuickOpenFileAsync(string absPath) => TryOpenProjectFileAsync(absPath);

    /// <summary>
    /// Shared Project / Quick Open dispatcher. Returns true when the engine handled the file
    /// (vs falling through to the OS shell).
    /// </summary>
    public async Task<bool> TryOpenProjectFileAsync(string absPath)
    {
        if (string.IsNullOrWhiteSpace(absPath) || !File.Exists(absPath)) return false;

        var ext = Path.GetExtension(absPath);
        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            ScriptEditorWindow.Open(this, absPath);
            return true;
        }

        if (ext.Equals(".scene", StringComparison.OrdinalIgnoreCase))
        {
            if (!await EnsureSafeToLoseUnsavedSceneAsync()) return true;
            await LoadSceneForEditorAsync(absPath, remember: true);
            Log.Info($"Scene loaded: {absPath}");
            return true;
        }

        if (ext.Equals(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            OpenPrefabStage(absPath);
            return true;
        }

        if (ext.Equals(".material", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mat", StringComparison.OrdinalIgnoreCase) ||
            Game_Engine.Views.Inspector.EditorModelDrop.IsModelExtension(ext) ||
            Game_Engine.Views.Inspector.ObjectReferenceEditor.IsImagePath(absPath))
        {
            ProjectService.SelectAssetForInspector(absPath);
            return true;
        }

        if (ext.Equals(".shader", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".shadergraph", StringComparison.OrdinalIgnoreCase))
        {
            OpenShaderEditor(absPath);
            return true;
        }

        if (ext.Equals(".biomegraph", StringComparison.OrdinalIgnoreCase))
        {
            OpenBiomeGraphEditor(absPath);
            return true;
        }

        if (ext.Equals(".blueprint", StringComparison.OrdinalIgnoreCase))
        {
            OpenBlueprintEditor(absPath);
            return true;
        }

        if (ext.Equals(".boneanim", StringComparison.OrdinalIgnoreCase))
        {
            OpenAnimationEditor(absPath);
            return true;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = absPath, UseShellExecute = true });
        }
        catch { /* ignore */ }
        return false;
    }

    /// <summary>Focus or create a Shader Editor tab and open the given <c>.shader</c> / <c>.shadergraph</c>.</summary>
    public void OpenShaderEditor(string path)
        => OpenOrFocusPanelAndLoad<ShaderEditorPanel>(p => p.OpenFile(path));

    /// <summary>Open a C# script or shader source file in <see cref="ScriptEditorWindow"/> at the given 1-based line.</summary>
    public void OpenSourceLocation(string absPath, int line1Based, int column1Based = 1)
    {
        if (string.IsNullOrWhiteSpace(absPath) || !File.Exists(absPath)) return;
        ScriptEditorWindow.OpenAtLine(this, absPath, Math.Max(1, line1Based));
    }

    /// <summary>Open a <c>.prefab</c> file in the isolated <see cref="PrefabStage"/>.</summary>
    public async void OpenPrefabStage(string absPath)
    {
        if (SceneService.PlayMode || RuntimeLifecycle.IsPlaying)
        {
            Log.Warning("[PrefabStage] Stop Play mode before editing a prefab.");
            return;
        }
        if (PrefabStage.IsOpen)
        {
            if (string.Equals(PrefabStage.CurrentPrefabPath, Path.GetFullPath(absPath), StringComparison.OrdinalIgnoreCase))
                return;
            if (!await ConfirmLeavePrefabStageAsync()) return;
        }
        if (PrefabStage.Open(absPath))
            ProjectService.SelectAssetForInspector(absPath);
    }

    /// <summary>Ask about unsaved prefab edits and return to the parent scene. False when cancelled.</summary>
    private async Task<bool> ConfirmLeavePrefabStageAsync()
    {
        if (!PrefabStage.IsOpen) return true;
        if (!SceneService.IsDirty) return PrefabStage.Close(saveFirst: false);
        var choice = await ShowUnsavedChangesPromptAsync($"Prefab '{PrefabStage.CurrentPrefabName}' has unsaved changes.\nSave before leaving?");
        if (choice == UnsavedChoice.Cancel) return false;
        return PrefabStage.Close(saveFirst: choice == UnsavedChoice.Save);
    }

    private void InstallPrefabStageBanner()
    {
        if (Content is not DockPanel rootDock) return;

        _prefabStageLabel = new TextBlock
        {
            Text = "Prefab Stage",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };

        var btnSave = new Button
        {
            Content = "Save Prefab",
            Padding = new Thickness(10, 3),
            FontSize = 12
        };
        btnSave.Click += (_, __) => PrefabStage.Save();

        var btnSaveExit = new Button
        {
            Content = "Save & Exit",
            Padding = new Thickness(10, 3),
            FontSize = 12
        };
        btnSaveExit.Click += (_, __) => PrefabStage.Close(saveFirst: true);

        var btnExit = new Button
        {
            Content = "Exit Prefab",
            Padding = new Thickness(10, 3),
            FontSize = 12
        };
        btnExit.Click += async (_, __) => await ConfirmLeavePrefabStageAsync();

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children = { btnSave, btnSaveExit, btnExit }
        };

        var grid = new Avalonia.Controls.Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        grid.Children.Add(_prefabStageLabel);
        Avalonia.Controls.Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        _prefabStageBanner = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#1D4ED8")),
            BorderBrush = new SolidColorBrush(Color.Parse("#3B82F6")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 5),
            Child = grid
        };
        DockPanel.SetDock(_prefabStageBanner, Dock.Top);

        int insertAt = rootDock.Children.Count > 0 ? 1 : 0;
        rootDock.Children.Insert(insertAt, _prefabStageBanner);
        UpdatePrefabStageUI();
    }

    private void UpdatePrefabStageUI()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdatePrefabStageUI);
            return;
        }

        if (_prefabStageBanner != null)
            _prefabStageBanner.IsVisible = PrefabStage.IsOpen;
        if (_prefabStageLabel != null)
        {
            _prefabStageLabel.Text = PrefabStage.IsOpen
                ? $"Editing Prefab: {PrefabStage.CurrentPrefabName}"
                : string.Empty;
            ToolTip.SetTip(_prefabStageLabel, PrefabStage.CurrentPrefabPath);
        }
        UpdateEditorWindowTitle();
    }

    /// <summary>Focus or create a Biome Graph tab/window and optionally open the given <c>.biomegraph</c>.</summary>
    public void OpenBiomeGraphEditor(string? path, bool preferFloat = false)
    {
        OpenOrFocusPanelAndLoad<BiomeGraphPanel>(p =>
        {
            if (!string.IsNullOrWhiteSpace(path))
                p.OpenFile(path);
        }, preferFloat: preferFloat, floatSize: new Size(1160, 740));
    }

    /// <summary>Focus or create a Blueprint tab and open the given <c>.blueprint</c>.</summary>
    public void OpenBlueprintEditor(string path)
        => OpenOrFocusPanelAndLoad<BlueprintGraphPanel>(p => p.OpenFile(path));

    /// <summary>Focus or create an Animation tab and load the given <c>.boneanim</c>.</summary>
    public void OpenAnimationEditor(string path)
        => OpenOrFocusPanelAndLoad<AnimationPanel>(p => p.OpenFile(path));

    void OpenOrFocusPanelAndLoad<TPanel>(Action<TPanel> open, bool preferFloat = false, Size? floatSize = null)
        where TPanel : Control
    {
        // Check already-floating panels first so we focus them instead of spawning a duplicate tab.
        if (_dock != null)
        {
            foreach (var f in _dock.FloatingPanels)
            {
                if (f.Content is TPanel floatingMatch)
                {
                    open(floatingMatch);
                    f.Window.Activate();
                    return;
                }
            }
        }

        TPanel? panel = null;
        TabControl? host = null;
        TabItem? tab = null;

        foreach (DockRegion region in Enum.GetValues<DockRegion>())
        {
            var tc = HostOf(region);
            foreach (var obj in tc.Items)
            {
                if (obj is TabItem ti && ti.Content is TPanel match)
                {
                    panel = match;
                    host = tc;
                    tab = ti;
                    break;
                }
            }
            if (panel != null) break;
        }

        if (panel == null)
        {
            if (!_registry.ContainsKey(typeof(TPanel)))
            {
                Log.Warning($"[Open] No dock registry entry for {typeof(TPanel).Name}");
                return;
            }
            var ctrl = AddPanel(typeof(TPanel));
            panel = (TPanel)ctrl;
            host = HostOf(_registry[typeof(TPanel)].Region);
            foreach (var obj in host.Items)
            {
                if (obj is TabItem ti && ReferenceEquals(ti.Content, panel))
                {
                    tab = ti;
                    break;
                }
            }
        }

        if (preferFloat && _dock != null)
        {
            open(panel);
            var size = floatSize ?? new Size(1160, 740);
            var pos = new PixelPoint(Position.X + 120, Position.Y + 90);
            _dock.Float(panel, pos, size);
            return;
        }

        if (host != null && tab != null)
            host.SelectedItem = tab;

        open(panel);
        Activate();
    }

    private async Task PromptLoadSceneAsync()
    {
        var dlg = new OpenFileDialog
        {
            AllowMultiple = false,
            Filters = new List<FileDialogFilter>
            {
                new FileDialogFilter { Name = "Scene", Extensions = { "scene" } }
            }
        };

        var result = await dlg.ShowAsync(this);
        var path = result?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!await EnsureSafeToLoseUnsavedSceneAsync()) return;
        await LoadSceneForEditorAsync(path, remember: true);
        Log.Info($"Scene loaded: {path}");
    }

    private async Task CreateEmptySceneFromPaletteAsync()
    {
        var panel = FindProjectPanel();
        if (panel is null)
        {
            AddPanel(typeof(ProjectPanel));
            panel = FindProjectPanel();
        }
        if (panel is null) return;
        await panel.CreateEmptySceneAsync();
    }

    private async Task OpenBuildSettingsAsync()
    {
        var dlg = new BuildSettingsWindow();
        await dlg.ShowDialog(this);
    }

    private async Task CloseProjectFromPaletteAsync()
    {
        if (!await EnsureSafeToLoseUnsavedSceneAsync()) return;
        ProjectService.Close();
        RefreshProjectUI();
        ExtensionService.Clear();
        RebuildExtensionMenus();
    }

    private async Task CompileScriptsFromPaletteAsync()
    {
        var (ok, files, types, error) = await ScriptEditorWindow.TryCompileAllProjectScriptsAsync();
        if (!ok)
        {
            ExtensionDiagnostics.RecordCompileReload(false, error ?? "compile failed");
            Log.Error($"Script compile failed: {error}");
            await ShowCompileError(error ?? "Script compile failed.");
            return;
        }
        if (files > 0 && !RuntimeLifecycle.IsPlaying) ScriptTypeReload.MigrateScene();
        ExtensionService.RefreshForCurrentProject();
        RefreshProjectUI();
        RebuildExtensionMenus();
        var msg = $"Scripts compiled ({files} files, {types} behavior types). Extensions reloaded.";
        ExtensionDiagnostics.RecordCompileReload(true, msg);
        Log.Success(msg);
    }


    // ---------- layout / tabs ----------
    public void RebuildExtensionMenus()
    {
        MergeExtensionPanelRegistryIntoDockRegistry();
        RegisterExtensionPanelCommands();
        RebuildAddonPanelsSubmenu();

        var host = this.FindControl<Menu>("MainMenu");
        if (host == null) { Log.Warning("[UI] RebuildExtensionMenus: MainMenu not found"); return; }

        var projectRoot = this.FindControl<MenuItem>("MI_ProjectRoot");
        var editRoot = this.FindControl<MenuItem>("MI_EditRoot");
        var assetsRoot = this.FindControl<MenuItem>("MI_AssetsRoot");
        var gameObjectRoot = this.FindControl<MenuItem>("MI_GameObjectRoot");
        var windowRoot = this.FindControl<MenuItem>("MI_WindowRoot");
        var SettingsRoot = this.FindControl<MenuItem>("MI_SettingsRoot");
        var helpRoot = this.FindControl<MenuItem>("MI_HelpRoot");

        //  Log.Info($"[UI] RebuildExtensionMenus: clearing old menu (was count={host.Items?.Count ?? 0})");
        host.Items.Clear();

        if (projectRoot != null) host.Items.Add(projectRoot);
        if (editRoot != null) host.Items.Add(editRoot);
        if (assetsRoot != null) host.Items.Add(assetsRoot);
        if (gameObjectRoot != null) host.Items.Add(gameObjectRoot);
        if (windowRoot != null) host.Items.Add(windowRoot);
        if (SettingsRoot != null) host.Items.Add(SettingsRoot);

        var customs = ExtensionService.BuildAvaloniaMenus();
        for (int i = 0; i < customs.Count; i++) host.Items.Add(customs[i]);
        if (helpRoot != null) host.Items.Add(helpRoot);

      //  Log.Info($"[UI] RebuildExtensionMenus: rebuilt total count={host.Items.Count} (project+window+customs={2 + customs.Count})");

        // dump what’s there
        //DumpMenu(host);
    }

    private void MergeExtensionPanelRegistryIntoDockRegistry()
    {
        foreach (var t in _extensionPanelTypes)
            _registry.Remove(t);
        _extensionPanelTypes.Clear();

        foreach (var e in ExtensionPanelRegistry.Entries)
        {
            _registry[e.PanelType] = (e.Title, e.Region, e.Factory);
            _extensionPanelTypes.Add(e.PanelType);
        }
    }

    private void RegisterExtensionPanelCommands()
    {
        CommandRegistry.UnregisterWhere(c => c.Id.StartsWith("editor.ext.panel.", StringComparison.OrdinalIgnoreCase));
        bool HasProject() => ProjectService.Current is not null;
        foreach (var e in ExtensionPanelRegistry.Entries)
        {
            var panelType = e.PanelType;
            var region = e.Region;
            CommandRegistry.Register(e.CommandId, $"Window: {e.Title} (add-on)", () => AddPanel(panelType, region), HasProject);
        }
    }

    private void RebuildAddonPanelsSubmenu()
    {
        if (this.FindControl<MenuItem>("MI_AddonPanelsRoot") is not { } root) return;
        root.Items.Clear();
        if (ExtensionPanelRegistry.Entries.Count == 0)
        {
            root.Header = "Add-on panels (none)";
            root.IsEnabled = false;
            return;
        }

        root.Header = "Add-on panels";
        root.IsEnabled = true;
        foreach (var e in ExtensionPanelRegistry.Entries)
        {
            var pt = e.PanelType;
            var reg = e.Region;
            var mi = new MenuItem { Header = e.Title };
            mi.Click += (_, __) => AddPanel(pt, reg);
            root.Items.Add(mi);
        }
    }

    private static void DumpMenu(Menu host)
    {
        int i = 0;
        foreach (var it in host.Items)
        {
            var head = (it as MenuItem)?.Header?.ToString() ?? it?.ToString() ?? "<null>";
            Log.Info($"[UI] Menu[{i++}] = {head}");
        }
    }

    private void OnExtensionsChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(RebuildExtensionMenus);
        else
            RebuildExtensionMenus();
    }





    private void AddInitialPanels()
    {
        AddPanel(typeof(HierarchyPanel));
        AddPanel(typeof(ScenePanel));
        AddPanel(typeof(InspectorPanel));
        AddPanel(typeof(ProjectPanel));
        AddPanel(typeof(ConsolePanel));
        AddPanel(typeof(GamePanel));
        AddPanel(typeof(AnimationPanel));
    }

    private string NextTitle(string baseTitle)
    {
        if (!_counts.TryGetValue(baseTitle, out var n)) n = 0;
        n++;
        _counts[baseTitle] = n;
        return n == 1 ? baseTitle : $"{baseTitle} {n}";
    }

    private Control AddPanel(Type panelType, DockRegion? regionOverride = null)
    {
        var (baseTitle, defaultRegion, factory) = _registry[panelType];
        var ctrl = factory();
        var title = NextTitle(baseTitle);
        var region = regionOverride ?? defaultRegion;
        _dock!.Add(ctrl, title, region);

        AddTabMenus(HostOf(region));
        return ctrl;
    }

    private TabControl HostOf(DockRegion r) => r switch
    {
        DockRegion.Left => LeftTabs,
        DockRegion.Center => CenterTabs,
        DockRegion.CenterSecondary => CenterGameTabs,
        DockRegion.Right => RightTabs,
        DockRegion.BottomLeft => BottomLeftTabs,
        _ => BottomTabs
    };

    private DockRegion RegionOfHost(TabControl host)
    {
        if (host == LeftTabs) return DockRegion.Left;
        if (host == CenterTabs) return DockRegion.Center;
        if (host == CenterGameTabs) return DockRegion.CenterSecondary;
        if (host == RightTabs) return DockRegion.Right;
        if (host == BottomLeftTabs) return DockRegion.BottomLeft;
        return DockRegion.Bottom;
    }

    private async Task InputRemappingAsync()
    {
        var dlg = new InputRemappingWindow();
        await dlg.ShowDialog(this);
    }

    private void ResetLayout(bool addDefaultPanels = true)
    {
        if (_dock is null) return;

        _dock.DockAllFloating();
        LeftTabs.Items.Clear();
        CenterTabs.Items.Clear();
        CenterGameTabs.Items.Clear();
        RightTabs.Items.Clear();
        BottomLeftTabs.Items.Clear();
        BottomTabs.Items.Clear();

        _dock = new DockManager(LeftTabs, CenterTabs, CenterGameTabs, RightTabs, BottomLeftTabs, BottomTabs);
        _dock.CanClosePanel = ConfirmPanelCloseAsync;
        _counts.Clear();
        if (addDefaultPanels)
            AddInitialPanels();

        AddTabMenus(LeftTabs);
        AddTabMenus(CenterTabs);
        AddTabMenus(CenterGameTabs);
        AddTabMenus(RightTabs);
        AddTabMenus(BottomLeftTabs);
        AddTabMenus(BottomTabs);
    }

    private void AddTabMenus(TabControl tc)
    {
        foreach (var obj in tc.Items)
        {
            if (obj is not TabItem tab || tab.ContextMenu != null) continue;
            if (tab.Content is not Control content || _dock is null) continue;

            var t = content.GetType();
            _registry.TryGetValue(t, out var info);
            var hostRegion = RegionOfHost(tc);

            var items = new List<object>();
            if (info.Factory is not null)
            {
                items.Add(Make($"New {info.Base} Tab", () => AddPanel(t, hostRegion)));
                items.Add(new Separator());
            }

            items.Add(Make("_Close", () => _ = _dock!.TryCloseAsync(content)));
            items.Add(new Separator());
            items.Add(Make("_Float", () => _dock!.Float(content)));
            items.Add(new Separator());
            items.Add(Make("Dock _Left", () => _dock!.DockTo(content, DockRegion.Left)));
            items.Add(Make("Dock _Center", () => _dock!.DockTo(content, DockRegion.Center)));
            items.Add(Make("Dock Center _Secondary", () => _dock!.DockTo(content, DockRegion.CenterSecondary)));
            items.Add(Make("Dock _Right", () => _dock!.DockTo(content, DockRegion.Right)));
            items.Add(Make("Dock _Bottom Left", () => _dock!.DockTo(content, DockRegion.BottomLeft)));
            items.Add(Make("Dock _Bottom", () => _dock!.DockTo(content, DockRegion.Bottom)));

            tab.ContextMenu = new ContextMenu { ItemsSource = items };
        }

        static MenuItem Make(string header, Action onClick)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, __) => onClick();
            return mi;
        }
    }

    // ---------- Project menu helpers ----------

    public void RefreshProjectUI()
    {
        var has = ProjectService.Current is not null;
        MI_CloseProject.IsEnabled = has;
        MI_RevealInExplorer.IsEnabled = has;
        MI_SaveScene.IsEnabled = has;
        MI_NewScene.IsEnabled = has;
        MI_SaveSceneAs.IsEnabled = has;
        MI_LoadScene.IsEnabled = has;
        MI_BuildSettings.IsEnabled = has;
        MI_ValidateProject.IsEnabled = has;
        MI_AutosaveRoot.IsEnabled = has;

        if (MI_RecentScenesRoot != null)
            MI_RecentScenesRoot.IsEnabled = has;

        UpdateEditorWindowTitle();

        if (!has)
        {
            RebuildRecentProjectsMenu();
            RebuildRecentScenesMenu();
            return;
        }

        var proj = ProjectService.Current!;
        MI_AutosaveEnabled.Header = proj.AutosaveEnabled ? "_Disable Autosave" : "_Enable Autosave";
        MI_AutosaveEnabled.IsChecked = proj.AutosaveEnabled;
        MI_Autosave1.IsChecked = proj.AutosaveIntervalMinutes == 1;
        MI_Autosave5.IsChecked = proj.AutosaveIntervalMinutes == 5;
        MI_Autosave10.IsChecked = proj.AutosaveIntervalMinutes == 10;
        RebuildRecentProjectsMenu();
        RebuildRecentScenesMenu();

        if (this.FindControl<MenuItem>("MI_ClearConsoleOnPlay") is { } ccPlay)
            ccPlay.IsChecked = EditorSettings.ClearConsoleOnPlay;
        if (this.FindControl<MenuItem>("MI_ScriptLineNumbers") is { } ln)
            ln.IsChecked = EditorSettings.ScriptEditorShowLineNumbers;
        if (this.FindControl<MenuItem>("MI_ScriptWordWrap") is { } ww)
            ww.IsChecked = EditorSettings.ScriptEditorWordWrap;
    }

    private async void OnNewProject(object? s, RoutedEventArgs e)
    {
        if (!await EnsureSafeToLoseUnsavedSceneAsync()) return;

        var parentDlg = new OpenFolderDialog { Title = "Choose parent folder for new project" };
        var parent = await parentDlg.ShowAsync(this);
        if (string.IsNullOrWhiteSpace(parent)) return;

        var nameDlg = new ProjectNameDialog { Title = "New Project" };
        var name = await nameDlg.ShowDialog<string?>(this);   // <-- ShowDialog<T>
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            ProjectService.CreateNew(parent, name, openAfterCreate: true);
            if (EditorSettings.IncludeStandardAssetsWhenCreatingProject && ProjectService.Current is { } proj)
            {
                if (!StandardAssetsInstaller.TryCopyToProject(proj.RootPath, out var stdErr) && stdErr is not null)
                    await ShowError($"Project was created, but standard assets were not copied:\n{stdErr}");
            }

            await ApplyProjectOpenedAfterCreateOrOpen();
        }
        catch (Exception ex)
        {
            await ShowError($"Failed to create project:\n{ex.Message}");
        }
    }

    private async void OnOpenProject(object? s, RoutedEventArgs e)
    {
        if (!await EnsureSafeToLoseUnsavedSceneAsync()) return;

        var dlg = new OpenFileDialog
        {
            AllowMultiple = false,
            Title = "Open project.json",
            Filters = { new FileDialogFilter { Name = "Project", Extensions = { "json" } } }
        };
        var files = await dlg.ShowAsync(this);
        if (files is not { Length: > 0 }) return;

        try
        {
            ProjectService.Open(files[0]);
            await ApplyProjectOpenedAfterCreateOrOpen();
        }
        catch (Exception ex)
        {
            await ShowError($"Failed to open project:\n{ex.Message}");
        }
    }

    internal async Task ApplyProjectOpenedAfterCreateOrOpen()
    {
        if (ProjectService.Current is { } opened)
            RecentProjectsStore.AddRecent(opened.ManifestPath);
        RefreshProjectUI();
        var openWatch = Stopwatch.StartNew();
        bool trusted = await ProjectOpenPrompts.EnsureTrustDecisionAsync(this);
        // A previous EditorScripts DLL can instantiate the last scene immediately.
        // Recompile first only when there is no DLL yet, so Behaviour types exist.
        bool compileFirst = trusted
            && ScriptCompiler.AreEditorScriptsStale()
            && !ScriptCompiler.HasCompiledEditorScripts();
        bool compiled = true;
        string? compileError = null;
        if (compileFirst)
            (compiled, compileError) = await TryRebuildProjectScriptsAsync();

        ExtensionService.RefreshForCurrentProject();
        RebuildExtensionMenus();
        SceneService.SetCurrentScenePath(null);
        SceneService.SetDirty(false);
        await LoadSceneForEditorAsync(ProjectService.GetLastOpenedSceneAbsolutePath(), remember: false);
        Log.Info($"[ProjectOpen] Hierarchy and scene ready in {openWatch.ElapsedMilliseconds} ms.");
        ProjectService.StartPendingAssetRefresh();
        await PaintEditorUiAsync();
        await ProjectOpenPrompts.OfferSceneRecoveryAsync(this);
        if (ProjectService.LastVersionCheck.Kind == ProjectService.EngineVersionRelation.NewerProject)
            ProjectOpenPrompts.Notify("Newer project version", ProjectService.LastVersionCheck.Message, Avalonia.Controls.Notifications.NotificationType.Warning);

        if (trusted && !compileFirst && ScriptCompiler.AreEditorScriptsStale())
        {
            (compiled, compileError) = await TryRebuildProjectScriptsAsync(onlyIfStale: true);
            if (compiled)
            {
                Game_Engine.Views.Inspector.ComponentCatalog.InvalidateScripts();
                if (!RuntimeLifecycle.IsPlaying)
                    ScriptTypeReload.MigrateScene();
                ExtensionService.RefreshForCurrentProject();
                RebuildExtensionMenus();
            }
        }
        if (!compiled)
            await ShowCompileError(compileError ?? "Script compile failed.");
    }

    private async Task TrustCurrentProjectAsync()
    {
        if (ProjectService.Current is not { } proj || !ProjectTrust.IsRestricted) return;
        ProjectTrust.Trust(proj);
        ProjectTrust.SetRestricted(false);
        var (compiled, compileError) = await TryRebuildProjectScriptsAsync();
        ExtensionService.RefreshForCurrentProject();
        RebuildExtensionMenus();
        Log.Success($"[Trust] '{proj.Name}' is now trusted; project scripts compiled.");
        if (!compiled)
            await ShowCompileError(compileError ?? "Script compile failed.");
    }

    private bool _watcherCompileRunning;

    /// <summary>Recompile after the Assets watcher saw .cs edits; Play recompiles stale scripts anyway, so skip while playing.</summary>
    private async Task RecompileChangedScriptsAsync()
    {
        if (_watcherCompileRunning || ProjectService.Current is null || ProjectTrust.IsRestricted
            || Game_Engine.Views.GameView.IsAnyViewPlaying)
            return;
        _watcherCompileRunning = true;
        try
        {
            var (ok, _) = await TryRebuildProjectScriptsAsync(onlyIfStale: true);
            if (ok)
            {
                Game_Engine.Views.Inspector.ComponentCatalog.InvalidateScripts();
                if (!RuntimeLifecycle.IsPlaying) ScriptTypeReload.MigrateScene();
                ExtensionService.RefreshForCurrentProject();
                RebuildExtensionMenus();
            }
        }
        finally { _watcherCompileRunning = false; }
    }

    internal async Task<(bool ok, string? error)> TryRebuildProjectScriptsAsync(bool onlyIfStale = false)
    {
        if (ProjectService.Current is null) return (true, null);
        if (onlyIfStale && !ScriptCompiler.AreEditorScriptsStale())
        {
            Log.Info("Project scripts are up to date.");
            return (true, null);
        }

        Log.Info("Compiling project scripts…");
        var (ok, files, types, error) = await ScriptEditorWindow.TryCompileAllProjectScriptsAsync();
        if (!ok)
        {
            ExtensionDiagnostics.RecordCompileReload(false, error ?? "compile failed");
            Log.Error($"Project script compile failed: {error}");
            return (false, error);
        }
        if (files > 0)
        {
            var msg = $"Project scripts compiled ({files} files, {types} behavior types).";
            ExtensionDiagnostics.RecordCompileReload(true, msg);
            Log.Success(msg);
        }
        return (true, null);
    }

    private async void OnMenuSaveScene_Click(object? sender, RoutedEventArgs e)
    {
        await SaveSceneAsync(forceSaveAsDialog: false);
    }

    
    private async void OnMenuLoadScene_Click(object? sender, RoutedEventArgs e)
        => await PromptLoadSceneAsync();


    private void RevealInExplorer()
    {
        var proj = ProjectService.Current;
        if (proj is null) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = proj.RootPath,
                UseShellExecute = true
            });
        }
        catch { /* ignore */ }
    }

    private void TryAutoLoadLastOpenedScene()
    {
        var lastScenePath = ProjectService.GetLastOpenedSceneAbsolutePath();
        if (string.IsNullOrWhiteSpace(lastScenePath)) return;

        try
        {
            SceneService.LoadFromFile(lastScenePath);
            Log.Info($"Auto-loaded last scene: {lastScenePath}");
        }
        catch (Exception ex)
        {
            Log.Warning($"Failed to auto-load last scene '{lastScenePath}': {ex.Message}");
        }
    }

    /// <summary>
    /// Load a scene so the Hierarchy can paint before planet graphs, bakes, and chunk meshes run.
    /// </summary>
    async Task LoadSceneForEditorAsync(string? path, bool remember)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        SceneService.BeginEditorReveal();
        try
        {
            SceneService.LoadFromFile(path);
            if (remember)
                ProjectService.RememberLastOpenedScene(path);
            if (!remember)
                Log.Info($"Auto-loaded last scene: {path}");
        }
        catch (Exception ex)
        {
            SceneService.EndEditorReveal();
            if (!remember)
                Log.Warning($"Failed to auto-load last scene '{path}': {ex.Message}");
            else
                throw;
            return;
        }

        Log.Info($"[ProjectOpen] Hierarchy objects ready in the scene tree.");
        await PaintEditorUiAsync();

        var planets = Game_Engine.Core.Component.PlanetTerrain.ActivePlanets.ToArray();
        for (int i = 0; i < planets.Length; i++)
        {
            planets[i]?.EnsureInitializedForEditor();
            await PaintEditorUiAsync();
        }

        SceneService.EndEditorReveal();
        SceneService.RequestFrame();
    }

    Task PaintEditorUiAsync()
        => Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask();

    private async Task<bool> SaveSceneAsync(bool forceSaveAsDialog)
    {
        if (PrefabStage.IsOpen)
        {
            if (!forceSaveAsDialog) return PrefabStage.Save();
            // Save As applies to the scene, so leave the stage first.
            if (!await ConfirmLeavePrefabStageAsync()) return false;
        }

        string? path = forceSaveAsDialog ? null : SceneService.CurrentScenePath;

        if (string.IsNullOrWhiteSpace(path))
        {
            var dlg = new SaveFileDialog
            {
                Filters = new List<FileDialogFilter>
                {
                    new FileDialogFilter { Name = "Scene", Extensions = { "scene" } }
                },
                DefaultExtension = "scene"
            };

            path = await dlg.ShowAsync(this);
            if (string.IsNullOrWhiteSpace(path)) return false;
        }

        SceneService.SaveToFile(path);
        SceneRecovery.DeleteFor(path);
        path = SceneService.CurrentScenePath ?? path;
        ProjectService.RememberLastOpenedScene(path);
        Log.Info($"Scene saved: {path}");
        return true;
    }

    private void ToggleAutosave()
    {
        if (ProjectService.Current is not { } proj) return;
        ProjectService.UpdateAutosaveSettings(!proj.AutosaveEnabled, proj.AutosaveIntervalMinutes);
        ProjectService.ReloadCurrentFromManifest();
        RefreshProjectUI();
    }

    private void SetAutosaveInterval(int minutes)
    {
        if (ProjectService.Current is not { } proj) return;
        ProjectService.UpdateAutosaveSettings(proj.AutosaveEnabled, minutes);
        ProjectService.ReloadCurrentFromManifest();
        RefreshProjectUI();
    }

    private async Task TryAutosaveTickAsync()
    {
        var proj = ProjectService.Current;
        bool dirty = PrefabStage.IsOpen ? PrefabStage.ParentSceneDirty : SceneService.IsDirty;
        if (proj is null || !proj.AutosaveEnabled || !dirty || RuntimeLifecycle.IsPlaying) return;

        var interval = TimeSpan.FromMinutes(Math.Clamp(proj.AutosaveIntervalMinutes, 1, 60));
        var last = SceneRecovery.LastWriteUtc > proj.ModifiedUtc ? SceneRecovery.LastWriteUtc : proj.ModifiedUtc;
        if (DateTime.UtcNow - last < interval) return;

        // Autosave never overwrites the scene file: it writes a recovery copy offered on the next open.
        try
        {
            var written = SceneRecovery.WriteRecovery("autosave");
            if (written != null && !_autosaveMissingPathLogged)
            {
                Log.Info($"Autosave writes recovery copies to {Path.GetDirectoryName(written)} ({proj.AutosaveIntervalMinutes} min interval).");
                _autosaveMissingPathLogged = true;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Autosave failed: {ex.Message}");
        }
        await Task.CompletedTask;
    }

    internal async Task<bool> EnsureSafeToLoseUnsavedSceneAsync()
    {
        // Bring the parent scene back so its own unsaved changes are checked below.
        if (!await ConfirmLeavePrefabStageAsync()) return false;

        if (!SceneService.IsDirty) return true;

        var choice = await ShowUnsavedChangesPromptAsync();
        if (choice == UnsavedChoice.Cancel) return false;
        if (choice == UnsavedChoice.DontSave) return true;

        return await SaveSceneAsync(forceSaveAsDialog: false);
    }

    private async Task<UnsavedChoice> ShowUnsavedChangesPromptAsync(string? message = null)
    {
        var tcs = new TaskCompletionSource<UnsavedChoice>();
        var msg = message ?? "You have unsaved scene changes.\nSave before continuing?";

        var btnSave = new Button { Content = "Save", MinWidth = 90 };
        var btnDontSave = new Button { Content = "Don't Save", MinWidth = 90 };
        var btnCancel = new Button { Content = "Cancel", MinWidth = 90 };

        var buttonBar = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Children = { btnSave, btnDontSave, btnCancel }
        };

        var dlg = new Window
        {
            Width = 460,
            Height = 170,
            Title = "Unsaved Changes",
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = msg, TextWrapping = TextWrapping.Wrap },
                    buttonBar
                }
            }
        };

        btnSave.Click += (_, __) => { tcs.TrySetResult(UnsavedChoice.Save); dlg.Close(); };
        btnDontSave.Click += (_, __) => { tcs.TrySetResult(UnsavedChoice.DontSave); dlg.Close(); };
        btnCancel.Click += (_, __) => { tcs.TrySetResult(UnsavedChoice.Cancel); dlg.Close(); };
        dlg.Closed += (_, __) => tcs.TrySetResult(UnsavedChoice.Cancel);

        await dlg.ShowDialog(this);
        return await tcs.Task;
    }

    private void RebuildRecentScenesMenu()
    {
        if (MI_RecentScenesRoot == null) return;
        MI_RecentScenesRoot.Items.Clear();

        if (ProjectService.Current is null)
        {
            MI_RecentScenesRoot.Items.Add(new MenuItem { Header = "(Open a project)", IsEnabled = false });
            return;
        }

        var paths = ProjectService.GetRecentSceneAbsolutePaths();
        if (paths.Count == 0)
        {
            MI_RecentScenesRoot.Items.Add(new MenuItem { Header = "(No recent scenes)", IsEnabled = false });
            return;
        }

        foreach (var abs in paths)
        {
            var mi = new MenuItem { Header = Path.GetFileName(abs) };
            ToolTip.SetTip(mi, abs);
            var pathCopy = abs;
            mi.Click += async (_, __) => await LoadRecentSceneFromPathAsync(pathCopy);
            MI_RecentScenesRoot.Items.Add(mi);
        }
    }

    private async Task LoadRecentSceneFromPathAsync(string absPath)
    {
        if (!await EnsureSafeToLoseUnsavedSceneAsync()) return;
        if (string.IsNullOrWhiteSpace(absPath) || !File.Exists(absPath))
        {
            Log.Warning("Recent scene file is missing or path is invalid.");
            RebuildRecentScenesMenu();
            return;
        }

        await LoadSceneForEditorAsync(absPath, remember: true);
        Log.Info($"Scene loaded: {absPath}");
        RebuildRecentScenesMenu();
    }

    private void RebuildRecentProjectsMenu()
    {
        if (MI_RecentRoot == null) return;
        MI_RecentRoot.Items.Clear();

        var currentManifest = ProjectService.Current?.ManifestPath;
        if (!string.IsNullOrWhiteSpace(currentManifest))
        {
            var pinCurrent = new MenuItem
            {
                Header = RecentProjectsStore.IsPinned(currentManifest)
                    ? "Unpin Current Project"
                    : "Pin Current Project"
            };
            pinCurrent.Click += (_, __) =>
            {
                RecentProjectsStore.TogglePinned(currentManifest);
                RebuildRecentProjectsMenu();
            };
            MI_RecentRoot.Items.Add(pinCurrent);
            MI_RecentRoot.Items.Add(new Separator());
        }

        var pinned = RecentProjectsStore.GetPinned();
        foreach (var manifestPath in pinned)
            MI_RecentRoot.Items.Add(MakeRecentMenuItem(manifestPath, pinnedItem: true));

        if (pinned.Count > 0) MI_RecentRoot.Items.Add(new Separator());

        var recents = RecentProjectsStore.GetRecents();
        foreach (var manifestPath in recents)
        {
            if (pinned.Any(p => string.Equals(p, manifestPath, StringComparison.OrdinalIgnoreCase)))
                continue;
            MI_RecentRoot.Items.Add(MakeRecentMenuItem(manifestPath, pinnedItem: false));
        }

        if (MI_RecentRoot.Items.Count == 0)
            MI_RecentRoot.Items.Add(new MenuItem { Header = "(No recent projects)", IsEnabled = false });
    }

    private MenuItem MakeRecentMenuItem(string manifestPath, bool pinnedItem)
    {
        var headerPrefix = pinnedItem ? "★ " : "";
        var mi = new MenuItem { Header = $"{headerPrefix}{manifestPath}" };

        mi.Click += async (_, __) => await OpenProjectByManifestPathAsync(manifestPath);
        return mi;
    }

    private async Task OpenProjectByManifestPathAsync(string manifestPath)
    {
        if (!await EnsureSafeToLoseUnsavedSceneAsync()) return;

        try
        {
            ProjectService.Open(manifestPath);
            await ApplyProjectOpenedAfterCreateOrOpen();
        }
        catch (Exception ex)
        {
            await ShowError($"Failed to open recent project:\n{ex.Message}");
        }
    }

    private void RunProjectValidation()
    {
        var issues = ProjectValidator.ValidateCurrentProject();
        if (issues.Count == 0)
        {
            Log.Success("Project validation passed. No missing references found.");
            return;
        }

        Log.Warning($"Project validation found {issues.Count} issue(s):");
        foreach (var issue in issues)
            Log.Warning("  - " + issue);
    }

    // super-lightweight error popup
    internal async System.Threading.Tasks.Task ShowError(string message)
    {
        var dlg = new Window
        {
            Width = 420,
            Height = 180,
            Title = "Error",
            Content = new TextBlock
            {
                Text = message,
                Margin = new Thickness(16),
                TextWrapping = TextWrapping.Wrap
            }
        };
        await dlg.ShowDialog(this);
    }

    internal async Task ShowCompileError(string message)
    {
        var text = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(message) ? "Script compile failed." : message,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent
        };

        var ok = new Button
        {
            Content = "OK",
            MinWidth = 88,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Margin = new Thickness(16, 8, 16, 16)
        };

        var hint = new TextBlock
        {
            Text = "Start was cancelled. Fix the errors and compile again.",
            Margin = new Thickness(16, 16, 16, 8),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };

        var root = new DockPanel();
        DockPanel.SetDock(ok, Dock.Bottom);
        DockPanel.SetDock(hint, Dock.Top);
        root.Children.Add(ok);
        root.Children.Add(hint);
        root.Children.Add(new ScrollViewer
        {
            Content = text,
            Margin = new Thickness(16, 0, 16, 0)
        });

        var dlg = new Window
        {
            Width = 720,
            Height = 440,
            MinWidth = 480,
            MinHeight = 260,
            Title = "Script compile failed",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true,
            Content = root
        };
        ok.Click += (_, __) => dlg.Close();
        await dlg.ShowDialog(this);
    }

    async void ShowAboutDialogAsync()
    {
        var ok = new Button
        {
            Content = "Close",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            MinWidth = 88,
            Margin = new Thickness(0, 12, 0, 0)
        };

        var logPath = FileLogger.CurrentLogFilePath;
        var infoLines = new System.Text.StringBuilder();
        infoLines.AppendLine($"Version: {ProjectService.EngineVersion} ({ProjectService.EngineCodename})");
        infoLines.AppendLine($"Runtime: .NET {Environment.Version}");
        infoLines.AppendLine("License: MIT (Copyright (c) 2025 Bitenode)");
        if (!string.IsNullOrWhiteSpace(logPath))
            infoLines.AppendLine($"Log File: {logPath}");

        var body = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = ProjectService.EngineDisplayName,
                    FontSize = 20,
                    FontWeight = FontWeight.SemiBold
                },
                new TextBlock
                {
                    Text = "3D Game Engine & Editor",
                    Opacity = 0.75,
                    FontSize = 13
                },
                new Separator { Margin = new Thickness(0, 6) },
                new TextBlock
                {
                    Text = infoLines.ToString().TrimEnd(),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12.5
                },
                ok
            }
        };

        var dlg = new Window
        {
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            Title = $"About {ProjectService.EngineDisplayName}",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = body
        };
        ok.Click += (_, __) => dlg.Close();
        await dlg.ShowDialog(this);
    }
}
