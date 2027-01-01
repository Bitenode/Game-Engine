using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using Game_Engine;
using Game_Engine.Core;
using Game_Engine.Core.Editor;
using Game_Engine.Views.Inspector;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Game_Engine.Views;

public sealed partial class ProjectPanel : UserControl
{
    // ---------------- Model ----------------
    public sealed class ProjectNode : INotifyPropertyChanged
    {
        bool _isExpanded;
        public string Name { get; set; } = "";
        public string FullPath { get; set; } = "";
        public bool IsFolder { get; set; }
        public bool IsPlaceholder { get; set; }
        public bool ChildrenLoaded { get; set; }
        public ProjectPanel? Owner { get; set; }
        public ProjectNode? Parent { get; set; }
        public ObservableCollection<ProjectNode> Children { get; } = new();
        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                if (value) Owner?.EnsureChildrenLoaded(this);
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        public override string ToString() => Name;
    }

    public ObservableCollection<ProjectNode> Roots { get; } = new();

    public string ProjectTitle =>
        ProjectService.Current is { } p ? $"{p.Name}  �  {p.RootPath}" : "No project open";

    private ContextMenu? _addMenu;

    // Drag state
    private Point _pressPt;
    private ProjectNode? _pressNode;
    private PointerPressedEventArgs? _pressArgs;
    private TreeViewItem? _dropTargetItem;

    public ProjectPanel()
    {
        InitializeComponent();
        DataContext = this;

        // Toolbar
        BtnRefresh.Click += (_, __) => RefreshDetectingMoves();
        _filterDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _filterDebounce.Tick += (_, __) =>
        {
            _filterDebounce.Stop();
            Refresh();
        };
        FilterText.TextChanged += (_, __) =>
        {
            if (BtnClearFilter is not null)
                BtnClearFilter.IsVisible = !string.IsNullOrEmpty(FilterText.Text);
            _filterDebounce.Stop();
            _filterDebounce.Start();
        };
        _watchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _watchDebounce.Tick += (_, __) => FlushWatcherChanges();

        AddHandler(KeyDownEvent, OnProjectPanelKeyDown, RoutingStrategies.Tunnel);

        // Tree interactions
        Tree.DoubleTapped += OnTreeDoubleTapped;
        Tree.SelectionChanged += OnTreeSelectionChanged;

        // Start internal drag
        Tree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerMovedEvent, OnTreePointerMoved, RoutingStrategies.Tunnel);

        // Enable drops + handlers (internal moves & OS file drops)
        DragDrop.SetAllowDrop(Tree, true); // <- attached property
        // Avalonia DragDrop events are Bubble-only — Tunnel handlers never fire.
        Tree.AddHandler(DragDrop.DragOverEvent, OnTreeDragOver, RoutingStrategies.Bubble);
        Tree.AddHandler(DragDrop.DragLeaveEvent, OnTreeDragLeave, RoutingStrategies.Bubble);
        Tree.AddHandler(DragDrop.DropEvent, OnTreeDrop, RoutingStrategies.Bubble);

        // Context menu for the tree
        Tree.ContextMenu = new ContextMenu
        {
            ItemsSource = new object[]
            {
                MakeMenu("_Open", async (_, __) => await OpenSelected()),
                MakeMenu("_Reveal in Explorer", (_, __) => RevealSelected()),
                MakeMenu("_Rename", async (_, __) => await RenameSelected()),
                MakeMenu("_Duplicate", async (_, __) => await DuplicateSelected()),
                MakeMenu("_Delete", async (_, __) => await DeleteSelected()),
                new Separator(),
                MakeMenu("Load _Additive", async (_, __) => await LoadAdditiveSelected()),
                MakeMenu("_Unload Additive", async (_, __) => await UnloadAdditiveSelected()),
                new Separator(),
                MakeMenu("_Refresh", (_, __) => Refresh()),
            }
        };

        // �+� dropdown
        _addMenu = new ContextMenu
        {
            ItemsSource = new object[]
            {
                MakeMenu("_New Folder",    async (_, __) => await NewFolder()),
                MakeMenu("New _C# Script", async (_, __) => await NewScript()),
                MakeMenu("New _Scene",     async (_, __) => await NewScene()),
                MakeMenu("New _Material",  async (_, __) => await NewMaterial()),
                MakeMenu("New _Data Asset…", async (_, __) => await NewDataAsset()),
                MakeMenu("New _Localization Table", async (_, __) => await NewLocalizationTable()),
                new Separator(),
                MakeMenu("_Import Files�", async (_, __) => await ImportFiles()),
            }
        };

        AttachedToVisualTree += (_, __) =>
        {
            ProjectService.ProjectOpened -= OnProjectOpened;
            ProjectService.ProjectOpened += OnProjectOpened;
            ProjectService.ProjectClosed -= OnProjectClosed;
            ProjectService.ProjectClosed += OnProjectClosed;
            ProjectService.Changed -= Refresh;
            ProjectService.Changed += Refresh;
            PreferencesWindow.Applied -= StartAssetWatcher;
            PreferencesWindow.Applied += StartAssetWatcher;
            StartAssetWatcher();
            Refresh();
        };
        DetachedFromVisualTree += (_, __) =>
        {
            ProjectService.ProjectOpened -= OnProjectOpened;
            ProjectService.ProjectClosed -= OnProjectClosed;
            ProjectService.Changed -= Refresh;
            PreferencesWindow.Applied -= StartAssetWatcher;
            _filterDebounce.Stop();
            StopAssetWatcher();
        };

        Refresh();
    }

    private readonly DispatcherTimer _filterDebounce;
    private readonly DispatcherTimer _watchDebounce;
    private FileSystemWatcher? _watcher;
    private readonly object _watchGate = new();
    private readonly HashSet<string> _pendingChanged = new(StringComparer.OrdinalIgnoreCase);
    private bool _pendingStructure;

    private void OnProjectOpened()
    {
        StartAssetWatcher();
        Refresh();
    }

    private void OnProjectClosed()
    {
        StopAssetWatcher();
        Refresh();
    }

    /// <summary>Public entry points for the main window's Assets menu.</summary>
    public Task CreateFolderAsync() => NewFolder();
    public Task CreateScriptAsync() => NewScript();
    public Task CreateMaterialAsync() => NewMaterial();
    public Task ImportFilesAsync() => ImportFiles();
    public void RefreshFromDisk() => RefreshDetectingMoves();

    /// <summary>Reveal the selected asset in Explorer, or the Assets folder when nothing is selected.</summary>
    public void RevealSelectedOrAssets()
    {
        if (SelectedNode is { } sel) { Reveal(sel); return; }
        if (ProjectService.Current is { } p && Directory.Exists(p.AssetsPath))
            Reveal(new ProjectNode { FullPath = p.AssetsPath, IsFolder = true });
    }

    // ---------------- Assets folder watcher ----------------

    private void StartAssetWatcher()
    {
        StopAssetWatcher();
        var p = ProjectService.Current;
        if (p is null || !EditorSettings.AutoRefreshAssets || !Directory.Exists(p.AssetsPath)) return;
        try
        {
            var w = new FileSystemWatcher(p.AssetsPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            w.Created += (_, e) => QueueWatcherChange(e.FullPath, structure: true);
            w.Deleted += (_, e) => QueueWatcherChange(e.FullPath, structure: true);
            w.Renamed += (_, e) => QueueWatcherChange(e.FullPath, structure: true);
            w.Changed += (_, e) => QueueWatcherChange(e.FullPath, structure: false);
            w.Error += (_, __) => QueueWatcherChange(null, structure: true);
            w.EnableRaisingEvents = true;
            _watcher = w;
        }
        catch (Exception ex)
        {
            Log.Warning($"[Assets] File watcher unavailable: {ex.Message}");
        }
    }

    private void StopAssetWatcher()
    {
        _watchDebounce.Stop();
        var w = _watcher;
        _watcher = null;
        if (w is null) return;
        try { w.EnableRaisingEvents = false; w.Dispose(); } catch { /* ignore */ }
        lock (_watchGate) { _pendingChanged.Clear(); _pendingStructure = false; }
    }

    // FileSystemWatcher raises on a thread-pool thread.
    private void QueueWatcherChange(string? path, bool structure)
    {
        lock (_watchGate)
        {
            if (path != null) _pendingChanged.Add(path);
            _pendingStructure |= structure;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_watcher is null) return;
            _watchDebounce.Stop();
            _watchDebounce.Start();
        });
    }

    private void FlushWatcherChanges()
    {
        _watchDebounce.Stop();
        string[] changed;
        bool structure;
        lock (_watchGate)
        {
            changed = _pendingChanged.ToArray();
            structure = _pendingStructure;
            _pendingChanged.Clear();
            _pendingStructure = false;
        }
        if (changed.Length == 0 && !structure) return;

        var result = ProjectAssetChanges.Classify(changed);
        foreach (var img in result.Textures)
            ProjectAssetChanges.ReimportTexture(img);
        if (result.Textures.Count > 0)
            SceneService.RequestFrame();
        if (result.Scripts.Count > 0)
        {
            ComponentCatalog.InvalidateScripts();
            Log.Info($"[Scripts] {result.Scripts.Count} script file(s) changed on disk — compiled components are stale until you recompile (Scripts: Compile).");
            ScriptsChangedOnDisk?.Invoke(result.Scripts);
        }
        if (structure)
            Refresh();
    }

    /// <summary>Raised on the UI thread with the .cs files the Assets watcher saw change.</summary>
    public static event Action<IReadOnlyList<string>>? ScriptsChangedOnDisk;

    // ---------------- UI helpers ----------------

    private static MenuItem MakeMenu(string header, EventHandler<RoutedEventArgs> onClick)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += onClick;
        return mi;
    }

    private void OnClearFilterClick(object? s, RoutedEventArgs e)
    {
        FilterText.Text = "";
        FilterText.Focus();
    }

    private async void OnNewFolderClick(object? s, RoutedEventArgs e) => await NewFolder();
    private async void OnNewScriptClick(object? s, RoutedEventArgs e) => await NewScript();
    private async void OnNewSceneClick(object? s, RoutedEventArgs e) => await NewScene();
    private async void OnEmptySceneClick(object? s, RoutedEventArgs e) => await NewScene();
    private async void OnNewMaterialClick(object? s, RoutedEventArgs e) => await NewMaterial();
    private async void OnNewDataAssetClick(object? s, RoutedEventArgs e) => await NewDataAsset();
    private async void OnNewLocalizationTableClick(object? s, RoutedEventArgs e) => await NewLocalizationTable();
    private async void OnImportFilesClick(object? s, RoutedEventArgs e) => await ImportFiles();

    private Window? OwnerWindow => this.GetVisualRoot() as Window;

    // ---------------- Refresh tree ----------------

    public void Refresh()
    {
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in Roots) CollectExpanded(r, expanded);
        var selectedPaths = SelectedNodes.Select(n => n.FullPath).ToList();
        bool firstLoad = Roots.Count == 0 && _expandedBeforeFilter == null;

        Roots.Clear();
        RefreshCore();

        bool filtering = !string.IsNullOrWhiteSpace(FilterText?.Text);
        if (filtering)
        {
            // Remember the unfiltered layout so clearing the filter restores it.
            _expandedBeforeFilter ??= expanded;
            foreach (var r in Roots) SetExpandedRecursive(r, true);
        }
        else
        {
            if (_expandedBeforeFilter != null)
            {
                expanded = _expandedBeforeFilter;
                _expandedBeforeFilter = null;
            }
            foreach (var r in Roots)
            {
                if (firstLoad && r.Name == "Assets") r.IsExpanded = true;
                ApplyExpanded(r, expanded);
            }
        }

        if (selectedPaths.Count > 0)
        {
            var found = new List<ProjectNode>();
            foreach (var path in selectedPaths)
            {
                var full = SafeFullPath(path);
                foreach (var r in Roots)
                    if (TryFindNodeByPath(r, full, out var n) && n != null) { found.Add(n); break; }
            }
            if (found.Count > 0)
            {
                _restoringSelection = true;
                try
                {
                    Tree.SelectedItems?.Clear();
                    foreach (var n in found) Tree.SelectedItems?.Add(n);
                }
                finally { _restoringSelection = false; }
            }
        }
    }

    /// <summary>True while <see cref="Refresh"/> re-selects the same files in the rebuilt tree.</summary>
    private bool _restoringSelection;

    private HashSet<string>? _expandedBeforeFilter;

    private static void CollectExpanded(ProjectNode n, HashSet<string> into)
    {
        if (!n.IsFolder) return;
        if (n.IsExpanded) into.Add(n.FullPath);
        foreach (var c in n.Children) CollectExpanded(c, into);
    }

    private void ApplyExpanded(ProjectNode n, HashSet<string> expanded)
    {
        if (!n.IsFolder) return;
        if (expanded.Contains(n.FullPath))
        {
            EnsureChildrenLoaded(n);
            n.IsExpanded = true;
        }
        foreach (var c in n.Children) ApplyExpanded(c, expanded);
    }

    private static void SetExpandedRecursive(ProjectNode n, bool value)
    {
        if (!n.IsFolder) return;
        n.IsExpanded = value;
        foreach (var c in n.Children) SetExpandedRecursive(c, value);
    }

    private static string SafeFullPath(string p)
    {
        try { return Path.GetFullPath(p); } catch { return p; }
    }

    private void RefreshCore()
    {

        var p = ProjectService.Current;
        if (TitleText is not null)
        {
            TitleText.Text = p is not null ? p.Name : "No project open";
            ToolTip.SetTip(TitleText, p is not null ? $"{p.Name}\n{p.RootPath}" : "No project open");
        }
        if (ProjectPathText is not null)
        {
            ProjectPathText.Text = p?.RootPath ?? "";
            ProjectPathText.IsVisible = p is not null && !string.IsNullOrWhiteSpace(p.RootPath);
            ToolTip.SetTip(ProjectPathText, p?.RootPath);
        }

        var hasProject = p is not null;
        if (BtnEmptyScene is not null) BtnEmptyScene.IsEnabled = hasProject;
        if (BtnAdd is not null) BtnAdd.IsEnabled = hasProject;
        if (BtnRefresh is not null) BtnRefresh.IsEnabled = hasProject;

        if (p is null)
        {
            UpdateEmptyState();
            return;
        }

        EnsureFolder(p.AssetsPath);
        EnsureFolder(p.ScenesPath);
        EnsureFolder(p.PackagesPath);
        EnsureFolder(p.BuildsPath);

        var q = (FilterText?.Text ?? "").Trim();
        if (q.Length == 0)
        {
            Roots.Add(LoadDirAsRoot(p.AssetsPath, "Assets"));
            Roots.Add(LoadDirAsRoot(p.ScenesPath, "Scenes"));
            Roots.Add(LoadDirAsRoot(p.PackagesPath, "Packages"));
            Roots.Add(LoadDirAsRoot(p.BuildsPath, "Builds"));
        }
        else
        {
            var ql = q.ToLowerInvariant();
            void AddIfAny(string dir, string label)
            {
                var n = LoadDirRecursiveFiltered(dir, label, parent: null, ql);
                if (n != null) Roots.Add(n);
            }

            AddIfAny(p.AssetsPath, "Assets");
            AddIfAny(p.ScenesPath, "Scenes");
            AddIfAny(p.PackagesPath, "Packages");
            AddIfAny(p.BuildsPath, "Builds");
        }

        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (EmptyStateOverlay is null || EmptyStateText is null) return;

        var p = ProjectService.Current;
        if (p is null)
        {
            EmptyStateText.Text = "No project open.";
            EmptyStateOverlay.IsVisible = true;
            return;
        }

        if (Roots.Count == 0)
        {
            EmptyStateText.Text = "No matching files or folders.";
            EmptyStateOverlay.IsVisible = true;
            return;
        }

        bool hasAnyAsset = Roots.Any(r => r.Children.Count > 0);
        if (!hasAnyAsset && string.IsNullOrWhiteSpace(FilterText?.Text))
        {
            EmptyStateText.Text = "No assets yet.\nUse + to create or import.";
            EmptyStateOverlay.IsVisible = true;
            return;
        }

        EmptyStateOverlay.IsVisible = false;
    }

    /// <summary>Focus the project filter field and select all text (e.g. Ctrl+F).</summary>
    public void FocusFilterBox()
    {
        FilterText.Focus();
        FilterText.SelectAll();
    }

    private async void OnProjectPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.F)
        {
            FocusFilterBox();
            e.Handled = true;
            return;
        }

        if (e.Source is TextBox || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox)
            return;
        if (Tree.SelectedItem is null) return;

        switch (e.Key)
        {
            case Key.Delete when e.KeyModifiers == KeyModifiers.None:
                e.Handled = true;
                await DeleteSelected();
                break;
            case Key.F2 when e.KeyModifiers == KeyModifiers.None:
                e.Handled = true;
                await RenameSelected();
                break;
            case Key.Enter when e.KeyModifiers == KeyModifiers.None:
                e.Handled = true;
                if (SelectedNode is { IsFolder: true } folder) folder.IsExpanded = !folder.IsExpanded;
                else await OpenSelected();
                break;
            case Key.D when e.KeyModifiers == KeyModifiers.Control:
                e.Handled = true;
                await DuplicateSelected();
                break;
        }
    }

    private static void EnsureFolder(string dir)
    {
        try { Directory.CreateDirectory(dir); } catch { /* ignore */ }
    }

    private ProjectNode LoadDirAsRoot(string dir, string display) => LoadDirShallow(dir, display, parent: null);

    /// <summary>One folder level only. Nested contents load when the folder is expanded, so project open does not walk Builds and Assets.</summary>
    private ProjectNode LoadDirShallow(string dir, string? overrideName, ProjectNode? parent)
    {
        var node = new ProjectNode
        {
            Name = overrideName ?? Path.GetFileName(dir),
            FullPath = dir,
            IsFolder = true,
            Parent = parent,
            Owner = this
        };
        if (FolderHasVisibleChild(dir))
        {
            node.Children.Add(new ProjectNode
            {
                Name = "",
                IsPlaceholder = true,
                Parent = node,
                Owner = this,
                ChildrenLoaded = true
            });
        }
        else
            node.ChildrenLoaded = true;
        return node;
    }

    static bool FolderHasVisibleChild(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        try
        {
            foreach (var _ in Directory.EnumerateDirectories(dir))
                return true;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (!IsHiddenSidecar(Path.GetFileName(f)))
                    return true;
            }
        }
        catch { /* unreadable folder stays collapsed */ }
        return false;
    }

    internal void EnsureChildrenLoaded(ProjectNode node)
    {
        if (!node.IsFolder || node.IsPlaceholder || node.ChildrenLoaded) return;
        node.ChildrenLoaded = true;
        node.Children.Clear();
        if (!Directory.Exists(node.FullPath)) return;
        try
        {
            foreach (var d in Directory.GetDirectories(node.FullPath).OrderBy(Path.GetFileName))
                node.Children.Add(LoadDirShallow(d, null, node));
            foreach (var f in Directory.GetFiles(node.FullPath).OrderBy(Path.GetFileName))
            {
                if (IsHiddenSidecar(Path.GetFileName(f))) continue;
                node.Children.Add(new ProjectNode
                {
                    Name = Path.GetFileName(f),
                    FullPath = f,
                    IsFolder = false,
                    Parent = node,
                    Owner = this,
                    ChildrenLoaded = true
                });
            }
        }
        catch { /* leave the folder empty if it cannot be read */ }
    }

    private static bool NameMatches(string name, string filterLower)
        => name.Contains(filterLower, StringComparison.OrdinalIgnoreCase);

    private static ProjectNode? LoadDirRecursiveFiltered(string dir, string? overrideName, ProjectNode? parent, string filterLower)
    {
        var node = new ProjectNode
        {
            Name = overrideName ?? Path.GetFileName(dir),
            FullPath = dir,
            IsFolder = true,
            Parent = parent
        };

        if (!Directory.Exists(dir)) return node;

        foreach (var d in Directory.GetDirectories(dir).OrderBy(Path.GetFileName))
        {
            var child = LoadDirRecursiveFiltered(d, null, node, filterLower);
            if (child != null)
                node.Children.Add(child);
        }

        foreach (var f in Directory.GetFiles(dir).OrderBy(Path.GetFileName))
        {
            var name = Path.GetFileName(f);
            if (IsHiddenSidecar(name)) continue;
            if (!NameMatches(name, filterLower)) continue;
            node.Children.Add(new ProjectNode
            {
                Name = name,
                FullPath = f,
                IsFolder = false,
                Parent = node
            });
        }

        if (node.Children.Count > 0)
            return node;

        var displayName = overrideName ?? Path.GetFileName(dir);
        return NameMatches(displayName, filterLower) ? node : null;
    }

    // ---------------- Create / Import actions ----------------

    private async Task NewFolder()
    {
        var p = ProjectService.Current;
        if (p is null) return;

        var baseDir = CurrentDirOrFallback(p.AssetsPath);
        var name = await AskText("New Folder", "Enter folder name:", "New Folder");
        if (string.IsNullOrWhiteSpace(name)) return;

        name = MakeSafeName(name);
        var path = UniquePath(Path.Combine(baseDir, name), isFolder: true);

        try
        {
            Directory.CreateDirectory(path);
            ProjectService.TouchModified();
        }
        catch (Exception ex)
        {
            await ShowError($"Failed to create folder:\n{ex.Message}");
        }

        Refresh();
    }

    private async Task NewScript()
    {
        var p = ProjectService.Current;
        if (p is null) return;

        var baseDir = CurrentDirOrFallback(p.AssetsPath);

        // Let the user type either "MyScript" or "MyScript.cs"
        var name = await AskText("New C# Script", "Enter script name:", "NewBehaviour.cs");
        if (string.IsNullOrWhiteSpace(name)) return;

        name = name.Trim();
        if (!name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            name += ".cs";

        name = MakeSafeName(name);

        // Ensure uniqueness on disk (may append " (1)" etc.)
        var path = UniquePath(Path.Combine(baseDir, name), isFolder: false);

        // Derive the class name from the *final* file name
        var finalFileNameNoExt = Path.GetFileNameWithoutExtension(path);
        var className = MakeValidClassName(finalFileNameNoExt);

        string template =
    @"using Game_Engine.Core;

    public class " + className + @" : Behavior
    {
        public override void Awake() { }

        public override void Start() { }
        
        public override void Update() { }

        public override void FixedUpdate() { }

        public override void LateUpdate() { }
        
        public override void OnEnable() { }

        public override void OnDisable() { }
        
        public override void OnDestroy() { }

    }
    ";

        try
        {
            File.WriteAllText(path, template);
            ProjectService.TouchModified();
        }
        catch (Exception ex)
        {
            await ShowError("Failed to create script:\n" + ex.Message);
            return;
        }

        Refresh();
        await OpenProjectPath(path);
    }

    private static string MakeValidClassName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "NewBehaviour";

        // Replace separators with underscores and strip invalid chars
        var sb = new System.Text.StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];

            // Treat common separators as underscore
            if (ch == ' ' || ch == '-' || ch == '.' || ch == '/' || ch == '\\')
                ch = '_';

            if (i == 0)
            {
                // First char must be letter or underscore
                if (char.IsLetter(ch) || ch == '_') sb.Append(ch);
                else if (char.IsDigit(ch)) { sb.Append('_'); sb.Append(ch); }
                else sb.Append('_');
            }
            else
            {
                // Subsequent chars: letters, digits, or underscore
                if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(ch);
                else sb.Append('_');
            }
        }

        // Collapse multiple underscores
        var s = sb.ToString();
        while (s.Contains("__")) s = s.Replace("__", "_");
        if (s == "_" || string.IsNullOrWhiteSpace(s)) s = "NewBehaviour";
        return s;
    }


    private async Task NewScene()
    {
        var p = ProjectService.Current;
        if (p is null) return;

        var defaultDir = Directory.Exists(p.ScenesPath) ? p.ScenesPath : p.RootPath;
        var baseDir = CurrentDirOrFallback(defaultDir);

        var name = await AskText("Empty Scene", "Enter scene file name:", "New Scene");
        if (string.IsNullOrWhiteSpace(name)) return;

        name = name.Trim();
        if (!name.EndsWith(".scene", StringComparison.OrdinalIgnoreCase))
            name += ".scene";

        name = MakeSafeName(name);
        var path = UniquePath(Path.Combine(baseDir, name), isFolder: false);

        try
        {
            SceneSerialization.SaveScene(path, Array.Empty<GameObject>());
            ProjectService.TouchModified();
        }
        catch (Exception ex)
        {
            await ShowError($"Failed to create scene:\n{ex.Message}");
            return;
        }

        Refresh();
        TryRevealPath(path);
    }

    /// <summary>Prompt for a name and write an empty versioned `.scene` file.</summary>
    public Task CreateEmptySceneAsync() => NewScene();

    private async Task NewMaterial()
    {
        var p = ProjectService.Current;
        if (p is null) return;

        var baseDir = CurrentDirOrFallback(p.AssetsPath);

        var name = await AskText("New Material", "Enter material file name:", "NewMaterial.material");
        if (string.IsNullOrWhiteSpace(name)) return;

        name = name.Trim();
        if (!name.EndsWith(".material", StringComparison.OrdinalIgnoreCase))
            name += ".material";

        name = MakeSafeName(name);
        var path = UniquePath(Path.Combine(baseDir, name), isFolder: false);

        // Use the filename as the material "name" field
        var matName = Path.GetFileNameWithoutExtension(path);

        
        string json =
        $@"{{
          ""name"": ""{matName}"",
          ""type"": ""Material"",
          ""version"": 1,
          ""shader"": """", 
          ""parameters"": {{
            ""Tint"": ""#FFFFFFFF"",
            ""Metallic"": 0,
            ""Roughness"": 0.5,
            ""Transparent"": false,
            ""AlphaCutoff"": 0.5
          }},
          ""textures"": {{
            ""Albedo"": null,
            ""Normal"": null,
            ""Metallic"": null,
            ""Roughness"": null,
            ""AmbientOcclusion"": null,
            ""Emissive"": null,
            ""Opacity"": null
          }}
        }}";

        try
        {
            File.WriteAllText(path, json);
            ProjectService.TouchModified(); // make the project know something changed
        }
        catch (Exception ex)
        {
            await ShowError($"Failed to create material:\n{ex.Message}");
            return;
        }

        Refresh();
        await OpenProjectPath(path);
    }

    private async Task NewDataAsset()
    {
        var p = ProjectService.Current;
        if (p is null) return;

        var types = Game_Engine.Core.Data.DataAsset.FindDataAssetTypes();
        if (types.Count == 0)
        {
            await ShowError(
                "No data asset types found.\n\n" +
                "Create a script with a class deriving from DataAsset, e.g.\n\n" +
                "using Game_Engine.Core.Data;\n\n" +
                "public class ItemData : DataAsset\n{\n    public string DisplayName { get; set; } = \"\";\n    public int Price { get; set; }\n}\n\n" +
                "then let scripts recompile and try again.");
            return;
        }

        var picked = await PickDataAssetType(types);
        if (picked is null) return;

        var baseDir = CurrentDirOrFallback(p.AssetsPath);
        var name = await AskText("New Data Asset", $"File name for the new {picked.Name}:", "New" + picked.Name + Game_Engine.Core.Data.DataAsset.Extension);
        if (string.IsNullOrWhiteSpace(name)) return;
        name = MakeSafeName(name.Trim());
        if (!name.EndsWith(Game_Engine.Core.Data.DataAsset.Extension, StringComparison.OrdinalIgnoreCase))
            name += Game_Engine.Core.Data.DataAsset.Extension;

        var path = UniquePath(Path.Combine(baseDir, name), isFolder: false);
        try
        {
            Game_Engine.Core.Data.DataAsset.CreateAsset(picked, path);
            ProjectService.TouchModified();
        }
        catch (Exception ex)
        {
            await ShowError($"Failed to create data asset:\n{ex.Message}");
            return;
        }

        Refresh();
        TryRevealPath(path);
        ProjectService.SelectAssetForInspector(path);
    }

    private async Task<Type?> PickDataAssetType(IReadOnlyList<Type> types)
    {
        var owner = OwnerWindow;
        var sorted = types.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        string Label(Type t) => string.IsNullOrEmpty(t.Namespace) ? t.Name : $"{t.Name}   ({t.Namespace})";

        var search = new TextBox { PlaceholderText = "Search types…" };
        var list = new ListBox { Height = 260 };
        void Fill()
        {
            var q = (search.Text ?? "").Trim();
            list.ItemsSource = sorted
                .Where(t => q.Length == 0 || t.FullName!.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Select(Label).ToList();
            if (list.ItemCount > 0) list.SelectedIndex = 0;
        }
        search.TextChanged += (_, __) => Fill();
        Fill();

        var ok = new Button { Content = "Create", IsDefault = true, MinWidth = 80 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        var dlg = new Window
        {
            Title = "Create Data Asset",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(12),
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Data asset type (classes deriving from DataAsset):" },
                    search,
                    list,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { ok, cancel }
                    }
                }
            }
        };

        Type? result = null;
        void Accept()
        {
            var label = list.SelectedItem as string;
            result = sorted.FirstOrDefault(t => Label(t) == label);
            if (result != null) dlg.Close();
        }
        ok.Click += (_, __) => Accept();
        list.DoubleTapped += (_, __) => Accept();
        cancel.Click += (_, __) => { result = null; dlg.Close(); };

        if (owner != null) await dlg.ShowDialog(owner);
        else
        {
            var tcs = new TaskCompletionSource();
            dlg.Closed += (_, __) => tcs.TrySetResult();
            dlg.Show();
            await tcs.Task;
        }
        return result;
    }

    private async Task NewLocalizationTable()
    {
        var p = ProjectService.Current;
        if (p is null) return;

        var baseDir = CurrentDirOrFallback(p.AssetsPath);
        if (string.Equals(Path.GetFullPath(baseDir).TrimEnd('\\', '/'), Path.GetFullPath(p.AssetsPath).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            baseDir = Path.Combine(p.AssetsPath, "Localization");

        var name = await AskText("New Localization Table", "Table name (saved as <name>.strings.csv):", "Strings");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = MakeSafeName(name.Trim());
        if (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.EndsWith(".strings", StringComparison.OrdinalIgnoreCase)) name = name[..^8];

        string path;
        try
        {
            Directory.CreateDirectory(baseDir);
            path = UniquePath(Path.Combine(baseDir, name + LocalizationTable.CsvSuffix), isFolder: false);
            var table = new LocalizationTable();
            table.AddLanguage(Localization.DefaultLanguage);
            table.Set(Localization.DefaultLanguage, "example.hello", "Hello!");
            table.Save(path);
            Localization.ReloadTables();
            ProjectService.TouchModified();
        }
        catch (Exception ex)
        {
            await ShowError($"Failed to create localization table:\n{ex.Message}");
            return;
        }

        Refresh();
        TryRevealPath(path);
        ProjectService.SelectAssetForInspector(path);
    }

    private async Task ImportFiles()
    {
        var p = ProjectService.Current;
        if (p is null) return;

        var dlg = new OpenFileDialog { Title = "Import files", AllowMultiple = true };
        var files = await dlg.ShowAsync(OwnerWindow);
        if (files is not { Length: > 0 }) return;

        var targetDir = CurrentDirOrFallback(p.AssetsPath);

        foreach (var src in files)
        {
            try
            {
                if (!File.Exists(src)) continue;
                var dst = UniquePath(Path.Combine(targetDir, Path.GetFileName(src)), isFolder: false);
                File.Copy(src, dst, overwrite: false);
            }
            catch (Exception ex)
            {
                await ShowError($"Failed to import '{Path.GetFileName(src)}':\n{ex.Message}");
            }
        }

        ProjectService.TouchModified();
        Refresh();
    }

    

    // ---------------- Selection / reveal / open ----------------

    private ProjectNode? SelectedNode => Tree.SelectedItem as ProjectNode;

    /// <summary>Selected rows, without rows whose ancestor folder is also selected.</summary>
    private List<ProjectNode> SelectedNodes
    {
        get
        {
            var all = Tree?.SelectedItems?.OfType<ProjectNode>().ToList() ?? new List<ProjectNode>();
            return all.Where(n => !all.Any(o => !ReferenceEquals(o, n) && IsAncestorOf(o, n))).ToList();
        }
    }

    private string CurrentDirOrFallback(string fallback)
    {
        var sel = SelectedNode;
        if (sel is null) return fallback;
        if (sel.IsFolder) return sel.FullPath;
        return Path.GetDirectoryName(sel.FullPath) ?? fallback;
    }

    private void RevealSelected()
    {
        var sel = SelectedNode;
        if (sel is null) return;
        Reveal(sel);
    }

    private async Task RenameSelected()
    {
        var sel = SelectedNode;
        if (sel is null || string.IsNullOrWhiteSpace(sel.FullPath)) return;
        var oldPath = sel.FullPath;
        var baseName = sel.IsFolder ? Path.GetFileName(oldPath) : Path.GetFileNameWithoutExtension(oldPath);
        var prompt = await AskText("Rename", "New name:", baseName);
        if (string.IsNullOrWhiteSpace(prompt)) return;

        string targetName = MakeSafeName(prompt.Trim());
        if (!sel.IsFolder)
        {
            var ext = Path.GetExtension(oldPath);
            if (!targetName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                targetName += ext;
        }

        var dir = Path.GetDirectoryName(oldPath) ?? "";
        var desired = Path.Combine(dir, targetName);
        if (string.Equals(desired, oldPath, StringComparison.Ordinal)) return;
        // Case-only renames target the same file on Windows, so UniquePath would append " 1".
        var dst = string.Equals(desired, oldPath, StringComparison.OrdinalIgnoreCase)
            ? desired
            : UniquePath(desired, sel.IsFolder);
        try
        {
            MoveAssetWithUndo(oldPath, dst, "Rename");
        }
        catch (Exception ex)
        {
            await ShowError($"Rename failed:\n{ex.Message}");
        }
        Refresh();
    }

    /// <summary>
    /// Move/rename a file or folder (plus its .meta/.import.json sidecars), rewrite every
    /// reference to it in project text assets and the open scene, and record one undo step
    /// that moves it back and rewrites the references again.
    /// </summary>
    private static void MoveAssetWithUndo(string src, string dst, string verb)
        => Game_Engine.Core.Assets.AssetReferenceRewriter.MoveAssetUndoable(src, dst, verb);

    /// <summary>Refresh the tree after re-scanning the asset database, so files moved
    /// outside the editor keep their references (matched by name + size + content hash).</summary>
    private void RefreshDetectingMoves()
    {
        var p = ProjectService.Current;
        if (p is not null && !string.IsNullOrEmpty(p.RootPath))
        {
            try
            {
                var r = Game_Engine.Core.Assets.AssetDatabase.Refresh(p.RootPath, rewriteReferences: true, SceneService.Root);
                if (r.Moves.Count > 0)
                    Log.Info($"[Assets] Detected {r.Moves.Count} externally moved asset(s); updated {r.ReferencesUpdated} reference(s).");
            }
            catch (Exception ex)
            {
                Log.Warning($"[Assets] Asset database refresh failed: {ex.Message}");
            }
        }
        Refresh();
    }

    private List<ProjectNode> EditableSelection()
        => SelectedNodes.Where(n => n.Parent != null && !string.IsNullOrWhiteSpace(n.FullPath)).ToList();

    private async Task DuplicateSelected()
    {
        var targets = EditableSelection();
        if (targets.Count == 0) return;
        var created = new List<string>();
        foreach (var sel in targets)
        {
            try { created.Add(ProjectFileOps.Duplicate(sel.FullPath)); }
            catch (Exception ex)
            {
                await ShowError($"Duplicate of '{sel.Name}' failed:\n{ex.Message}");
            }
        }
        if (created.Count == 0) return;
        ProjectService.TouchModified();
        Refresh();
        TryRevealPath(created[^1]);
    }

    private async Task DeleteSelected()
    {
        var targets = EditableSelection();
        if (targets.Count == 0) return;
        string what = targets.Count == 1 ? $"'{targets[0].Name}'" : $"{targets.Count} items";
        if (!await Confirm("Delete", $"Move {what} to the Recycle Bin?\nImport settings and .meta sidecars go with them."))
            return;
        foreach (var sel in targets)
        {
            try { ProjectFileOps.Delete(sel.FullPath, toRecycleBin: true); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await ShowError($"Delete of '{sel.Name}' failed:\n{ex.Message}");
            }
        }
        ProjectService.TouchModified();
        Refresh();
    }

    private Task<bool> Confirm(string title, string message)
        => EditorDialogs.ConfirmAsync(OwnerWindow, title, message, okText: "Delete");

    /// <summary>Project-relative or absolute path — select and expand the Project tree to it.</summary>
    public bool TryRevealPath(string relativeOrAbs)
    {
        var p = ProjectService.Current;
        if (p == null) return false;
        var normalized = relativeOrAbs.Replace('/', Path.DirectorySeparatorChar);
        string abs = Path.IsPathRooted(normalized)
            ? Path.GetFullPath(normalized)
            : Path.GetFullPath(Path.Combine(p.RootPath, normalized));

        foreach (var root in Roots)
        {
            if (!TryFindNodeByPath(root, abs, out var node)) continue;
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var tvi in Tree.GetVisualDescendants().OfType<TreeViewItem>())
                {
                    if (tvi.DataContext is ProjectNode pn && IsAncestorOf(pn, node))
                        tvi.IsExpanded = true;
                }
                Tree.SelectedItem = node;
                foreach (var tvi in Tree.GetVisualDescendants().OfType<TreeViewItem>())
                {
                    if (tvi.DataContext == node)
                    {
                        tvi.BringIntoView();
                        break;
                    }
                }
            });
            return true;
        }
        return false;
    }

    private static bool IsAncestorOf(ProjectNode anc, ProjectNode desc)
    {
        for (var x = desc.Parent; x != null; x = x.Parent)
        {
            if (x == anc) return true;
        }
        return false;
    }

    private bool TryFindNodeByPath(ProjectNode n, string absFull, out ProjectNode? found)
    {
        if (!n.IsPlaceholder && string.Equals(Path.GetFullPath(n.FullPath), absFull, StringComparison.OrdinalIgnoreCase))
        {
            found = n;
            return true;
        }
        if (n.IsFolder && !n.IsPlaceholder)
        {
            string prefix = Path.GetFullPath(n.FullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (absFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                EnsureChildrenLoaded(n);
        }
        foreach (var c in n.Children)
        {
            if (TryFindNodeByPath(c, absFull, out found))
                return true;
        }
        found = null;
        return false;
    }

    private static void Reveal(ProjectNode node)
    {
        try
        {
            var path = node.FullPath;
            if (node.IsFolder && Directory.Exists(path) || File.Exists(path))
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
        }
        catch { /* ignore */ }
    }

    private void OnTreeSelectionChanged(object? s, SelectionChangedEventArgs e)
    {
        if (_restoringSelection) return;
        var node = SelectedNode;
        if (node is null || node.IsFolder) return;

        // Single-click: inspector for material/prefab/model/texture (editors open on double-click / Open).
        var ext = Path.GetExtension(node.FullPath);
        if (ext.Equals(".material", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mat", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".prefab", StringComparison.OrdinalIgnoreCase) ||
            EditorModelDrop.IsModelExtension(ext) ||
            ObjectReferenceEditor.IsImagePath(node.FullPath) ||
            IsInspectorOnlyAsset(node.FullPath))
        {
            ProjectService.SelectAssetForInspector(node.FullPath);
        }
    }

    /// <summary>Texture import settings travel with their image (rename/move) and are edited in the image Inspector.</summary>
    private static bool IsHiddenSidecar(string fileName)
        => fileName.EndsWith(".import.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>Data assets and localization tables are edited in the Inspector.</summary>
    private static bool IsInspectorOnlyAsset(string path)
        => path.EndsWith(Game_Engine.Core.Data.DataAsset.Extension, StringComparison.OrdinalIgnoreCase)
           || LocalizationTable.IsTablePath(path)
           || Path.GetFileName(path).Equals("localization.settings.json", StringComparison.OrdinalIgnoreCase);

    private async void OnTreeDoubleTapped(object? s, RoutedEventArgs e)
    {
        var node = NodeFromObject(e.Source) ?? SelectedNode;
        if (node is null) return;

        if (!node.IsFolder)
        {
            if (await OpenProjectPath(node.FullPath))
                return;
        }

        Reveal(node);
    }

    private async Task OpenSelected()
    {
        var node = SelectedNode;
        if (node is null || node.IsFolder) return;
        if (!await OpenProjectPath(node.FullPath))
            Reveal(node);
    }

    Task LoadAdditiveSelected()
    {
        var node = SelectedNode;
        if (node is null || node.IsFolder || !node.FullPath.EndsWith(".scene", StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning("[Editor] Load Additive: right-click a .scene file.");
            return Task.CompletedTask;
        }
        if (SceneService.PlayMode)
        {
            Log.Warning("[Editor] Load Additive: stop Play first (Play changes are discarded on Stop).");
            return Task.CompletedTask;
        }
        if (SceneService.CurrentScenePath is { } cur
            && string.Equals(Path.GetFullPath(cur), Path.GetFullPath(node.FullPath), StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning($"[Editor] Load Additive: '{node.Name}' is already the open scene.");
            return Task.CompletedTask;
        }

        if (PrefabStage.IsOpen)
        {
            Log.Warning("[PrefabStage] Exit the prefab stage before loading an additive scene.");
            return Task.CompletedTask;
        }

        int before = SceneService.Root.Count;
        int n;
        try
        {
            n = SceneManager.LoadAdditiveImmediate(node.FullPath);
        }
        catch (Exception ex)
        {
            Log.Error($"[Editor] Load Additive failed for '{node.Name}': {ex.Message}");
            return Task.CompletedTask;
        }

        if (n == 0)
        {
            Log.Warning($"[Editor] Load Additive: '{node.Name}' has no root objects (or could not be resolved).");
            return Task.CompletedTask;
        }

        var added = SceneService.Root.Skip(before).ToList();
        if (added.Count > 0)
            SelectionService.SetMultiple(added);
        SceneService.NotifyChanged(markDirty: false);
        Log.Success($"[Editor] Loaded additive scene '{node.Name}' ({n} root object(s)) — shown in Hierarchy with a [{Path.GetFileNameWithoutExtension(node.FullPath)}] tag.");
        return Task.CompletedTask;
    }

    async Task UnloadAdditiveSelected()
    {
        var node = SelectedNode;
        if (node is null || node.IsFolder || !node.FullPath.EndsWith(".scene", StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning("[Editor] Unload Additive: right-click a loaded additive .scene file.");
            return;
        }
        if (OwnerWindow is MainWindow main && !await main.EnsureSafeToLoseUnsavedSceneAsync())
            return;
        string name = Path.GetFileNameWithoutExtension(node.FullPath);
        if (SceneManager.UnloadAdditiveImmediate(name))
            Log.Info($"[Editor] Unloaded additive scene '{name}'.");
        else
            Log.Warning($"[Editor] Additive scene '{name}' is not loaded.");
    }

    private async Task<bool> OpenProjectPath(string absPath)
    {
        if (IsInspectorOnlyAsset(absPath))
        {
            ProjectService.SelectAssetForInspector(absPath);
            return true;
        }
        if (OwnerWindow is MainWindow main)
            return await main.TryOpenProjectFileAsync(absPath);

        // Fallback without MainWindow (shouldn't happen in normal docking).
        var ext = Path.GetExtension(absPath);
        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            ScriptEditorWindow.Open(OwnerWindow, absPath);
            return true;
        }
        if (ext.Equals(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            PrefabStage.Open(absPath);
            ProjectService.SelectAssetForInspector(absPath);
            return true;
        }
        if (ext.Equals(".material", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mat", StringComparison.OrdinalIgnoreCase) ||
            EditorModelDrop.IsModelExtension(ext) ||
            ObjectReferenceEditor.IsImagePath(absPath))
        {
            ProjectService.SelectAssetForInspector(absPath);
            return true;
        }
        if (ext.Equals(".shader", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".shadergraph", StringComparison.OrdinalIgnoreCase))
        {
            ShaderEditorPanel.Open(OwnerWindow, absPath);
            return true;
        }
        if (ext.Equals(".biomegraph", StringComparison.OrdinalIgnoreCase))
        {
            BiomeGraphPanel.Open(OwnerWindow, absPath);
            return true;
        }
        if (ext.Equals(".blueprint", StringComparison.OrdinalIgnoreCase))
        {
            BlueprintGraphPanel.Open(OwnerWindow, absPath);
            return true;
        }
        if (ext.Equals(".boneanim", StringComparison.OrdinalIgnoreCase))
        {
            AnimationPanel.Open(OwnerWindow, absPath);
            return true;
        }
        return false;
    }

    

    // ---------------- Internal drag & drop ----------------

    private void OnTreePointerPressed(object? s, PointerPressedEventArgs e)
    {
        _pressPt = e.GetPosition(Tree);
        _pressNode = NodeFromObject(e.Source);
        _pressArgs = e;

        // Context-menu commands act on SelectedNode, so right-click must select the row under the cursor.
        if (_pressNode != null && e.GetCurrentPoint(Tree).Properties.IsRightButtonPressed
            && Tree.SelectedItems?.Contains(_pressNode) != true)
            Tree.SelectedItem = _pressNode;
    }

    private async void OnTreePointerMoved(object? s, PointerEventArgs e)
    {
        if (e.GetCurrentPoint(Tree).Properties.IsLeftButtonPressed && _pressNode != null)
        {
            var p = e.GetPosition(Tree);
            var dx = p.X - _pressPt.X;
            var dy = p.Y - _pressPt.Y;
            if ((dx * dx + dy * dy) > 9) // ~3px
            {
                var path = _pressNode.FullPath;
                var transfer = new DataTransfer();
                transfer.Add(DataTransferItem.Create(EditorDragFormats.ProjectNodePath, path));

                if (File.Exists(path) && TopLevel.GetTopLevel(this) is { } top)
                {
                    var file = await top.StorageProvider.TryGetFileFromPathAsync(path);
                    if (file != null)
                        transfer.Add(DataTransferItem.CreateFile(file));
                }

                if (_pressArgs != null)
                    await DragDrop.DoDragDropAsync(_pressArgs, transfer, DragDropEffects.Copy | DragDropEffects.Move);
                _pressNode = null;
                _pressArgs = null;
            }
        }
    }


    private void SetDropTarget(TreeViewItem? item)
    {
        if (_dropTargetItem == item) return;
        _dropTargetItem?.Classes.Remove("drop-target");
        _dropTargetItem = item;
        _dropTargetItem?.Classes.Add("drop-target");
    }

    private TreeViewItem? FindTreeViewItemForNode(ProjectNode node)
    {
        return Tree.GetVisualDescendants()
            .OfType<TreeViewItem>()
            .FirstOrDefault(tvi => ReferenceEquals(tvi.DataContext, node));
    }

    private void OnTreeDragLeave(object? s, DragEventArgs e)
    {
        SetDropTarget(null);
    }

    private void OnTreeDragOver(object? s, DragEventArgs e)
    {
        var target = NodeFromObject(e.Source);
        var targetFolder = GetDropFolder(target);
        if (targetFolder is null)
        {
            e.DragEffects = DragDropEffects.None;
            SetDropTarget(null);
            return;
        }

        // Internal move?
        if (e.Payload().GetProjectNodePath() != null)
        {
            var src = e.Payload().GetProjectNodePath();
            if (string.IsNullOrWhiteSpace(src))
            {
                e.DragEffects = DragDropEffects.None;
                SetDropTarget(null);
                return;
            }

            // cannot drop into itself or descendant
            if (IsSameOrDescendant(src, targetFolder.FullPath))
            {
                e.DragEffects = DragDropEffects.None;
                SetDropTarget(null);
            }
            else
            {
                e.DragEffects = DragDropEffects.Move;
                SetDropTarget(FindTreeViewItemForNode(targetFolder));
            }

            e.Handled = true;
            return;
        }

        // OS files drop
        if (e.Payload().HasFiles)
        {
            e.DragEffects = DragDropEffects.Copy;
            SetDropTarget(FindTreeViewItemForNode(targetFolder));
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.None;
        SetDropTarget(null);
    }

    private async void OnTreeDrop(object? s, DragEventArgs e)
    {
        SetDropTarget(null);
        var target = NodeFromObject(e.Source);
        var targetFolder = GetDropFolder(target);
        if (targetFolder is null) return;

        // Internal move
        if (e.Payload().GetProjectNodePath() != null)
        {
            var src = e.Payload().GetProjectNodePath();
            if (string.IsNullOrWhiteSpace(src)) return;

            try
            {
                await MovePathAsync(src, targetFolder.FullPath);
                ProjectService.TouchModified();
                Refresh();
            }
            catch (Exception ex)
            {
                await ShowError($"Move failed:\n{ex.Message}");
            }
            e.Handled = true;
            return;
        }

        // OS files drop
        if (e.Payload().HasFiles)
        {
            var files = e.Payload().GetFilePaths();
            if (files != null)
            {
                foreach (var src in files)
                {
                    try
                    {
                        if (!File.Exists(src)) continue;
                        var dst = UniquePath(Path.Combine(targetFolder.FullPath, Path.GetFileName(src)), isFolder: false);
                        File.Copy(src, dst, overwrite: false);
                    }
                    catch (Exception ex)
                    {
                        await ShowError($"Failed to import '{Path.GetFileName(src)}':\n{ex.Message}");
                    }
                }
                ProjectService.TouchModified();
                Refresh();
                e.Handled = true;
            }
        }
    }

    private static ProjectNode? NodeFromObject(object? src)
    {
        if (src is not Control c) return null;
        return c.DataContext as ProjectNode
               ?? c.FindAncestorOfType<TreeViewItem>()?.DataContext as ProjectNode;
    }

    private static ProjectNode? GetDropFolder(ProjectNode? node)
    {
        if (node is null) return null;
        return node.IsFolder ? node : node.Parent;
    }

    private static bool IsSameOrDescendant(string srcPath, string dstFolder)
    {
        var s = Path.GetFullPath(srcPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var d = Path.GetFullPath(dstFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(s, d, StringComparison.OrdinalIgnoreCase)) return true;
        if (Directory.Exists(s))
            return d.StartsWith(s + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static async Task MovePathAsync(string src, string dstFolder)
    {
        bool isFolder = Directory.Exists(src);
        if (!isFolder && !File.Exists(src)) return;

        var srcParent = Path.GetDirectoryName(Path.GetFullPath(src).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.Equals(srcParent?.TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(dstFolder).TrimEnd(Path.DirectorySeparatorChar),
                          StringComparison.OrdinalIgnoreCase))
            return; // dropped onto its own folder

        Directory.CreateDirectory(dstFolder);
        var dst = UniquePath(Path.Combine(dstFolder, Path.GetFileName(src)), isFolder);
        MoveAssetWithUndo(src, dst, "Move");
        await Task.Yield();
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: false);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }

    // ---------------- Small helpers ----------------

    private static string MakeSafeName(string name)
    {
        var cleaned = string.Concat(name.Select(ch =>
            char.IsLetterOrDigit(ch) || ch is ' ' or '_' or '-' or '.' ? ch : '_')).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "NewItem" : cleaned;
    }

    private static string UniquePath(string path, bool isFolder)
    {
        if (isFolder)
        {
            if (!Directory.Exists(path)) return path;
            var baseName = path;
            int i = 1;
            while (Directory.Exists($"{baseName} ({i})")) i++;
            return $"{baseName} ({i})";
        }
        else
        {
            if (!File.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path) ?? "";
            var name = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            int i = 1;
            string candidate;
            do { candidate = Path.Combine(dir, $"{name} ({i++}){ext}"); }
            while (File.Exists(candidate));
            return candidate;
        }
    }

    private async Task<string?> AskText(string title, string prompt, string initial)
    {
        var tcs = new TaskCompletionSource<string?>();
        var tb = new TextBox { Text = initial, Width = 260, Margin = new Thickness(0, 8, 0, 12) };
        var ok = new Button { Content = "OK", MinWidth = 80, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };

        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = prompt });
        panel.Children.Add(tb);
        var row = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        row.Children.Add(cancel);
        row.Children.Add(ok);
        panel.Children.Add(row);

        var win = new Window
        {
            Title = title,
            Width = 360,
            Height = 160,
            Content = panel,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        ok.Click += (_, __) => { tcs.TrySetResult(tb.Text); win.Close(); };
        cancel.Click += (_, __) => { tcs.TrySetResult(null); win.Close(); };

        await win.ShowDialog(OwnerWindow);
        return await tcs.Task;
    }

    private async Task ShowError(string message)
    {
        var win = new Window
        {
            Title = "Error",
            Width = 420,
            Height = 180,
            Content = new TextBlock
            {
                Text = message,
                Margin = new Thickness(16),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            },
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        await win.ShowDialog(OwnerWindow);
    }
}

/// <summary>Maps a ProjectNode to a vector icon Geometry based on folder/file extension.</summary>
public sealed class ProjectIconConverter : IValueConverter
{
    private static readonly Geometry FolderGeom   = Geometry.Parse("M3,6 C3,4.9 3.9,4 5,4 L9.5,4 L11.5,6.5 L19,6.5 C20.1,6.5 21,7.4 21,8.5 L21,18 C21,19.1 20.1,20 19,20 L5,20 C3.9,20 3,19.1 3,18 Z");
    private static readonly Geometry SceneGeom    = Geometry.Parse("M3,6 L21,6 L21,19 L3,19 Z M3,10 L21,10 M7,6 L9,10 M13,6 L15,10");
    private static readonly Geometry PrefabGeom   = Geometry.Parse("M12,3 L20,7.5 L20,16.5 L12,21 L4,16.5 L4,7.5 Z M12,12 L20,7.5 M12,12 L4,7.5 M12,12 L12,21");
    private static readonly Geometry ScriptGeom   = Geometry.Parse("M8,7 L3,12 L8,17 M16,7 L21,12 L16,17 M14,5 L10,19");
    private static readonly Geometry MaterialGeom = Geometry.Parse("M12,4 A8,8 0 1,0 12,20 A8,8 0 1,0 12,4 M12,4 C9,7 9,17 12,20 M4,12 L20,12");
    private static readonly Geometry ImageGeom    = Geometry.Parse("M3,5 L21,5 L21,19 L3,19 Z M4,17 L9.5,11.5 L14,16 L16.5,13.5 L20,17 M8.5,9 A1.2,1.2 0 1,0 8.5,11.4 A1.2,1.2 0 1,0 8.5,9");
    private static readonly Geometry ModelGeom    = Geometry.Parse("M12,3 L20,8 L12,13 L4,8 Z M4,12.5 L12,17.5 L20,12.5 M4,16.5 L12,21.5 L20,16.5");
    private static readonly Geometry AudioGeom    = Geometry.Parse("M4,9 L8,9 L13,5 L13,19 L8,15 L4,15 Z M16,9 C17.5,10.5 17.5,13.5 16,15 M18.5,6.5 C21,9.5 21,14.5 18.5,17.5");
    private static readonly Geometry FileGeom     = Geometry.Parse("M6,3 L14,3 L19,8 L19,21 L6,21 Z M14,3 L14,8 L19,8");

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ProjectPanel.ProjectNode node)
            return FileGeom;

        if (node.IsFolder)
            return FolderGeom;

        var ext = Path.GetExtension(node.Name).ToLowerInvariant();
        return ext switch
        {
            ".scene" => SceneGeom,
            ".prefab" => PrefabGeom,
            ".cs" or ".shader" or ".shadergraph" or ".hlsl" or ".glsl" => ScriptGeom,
            ".biomegraph" or ".blueprint" => PrefabGeom,
            ".boneanim" => AudioGeom,
            ".material" or ".mat" => MaterialGeom,
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".webp" or ".gif" or ".hdr" or ".exr" or ".dds" or ".tif" or ".tiff" or ".psd" or ".psb" => ImageGeom,
            ".fbx" or ".obj" or ".gltf" or ".glb" or ".dae" or ".stl" or ".3ds" or ".blend" or ".mesh" => ModelGeom,
            ".wav" or ".mp3" or ".ogg" or ".flac" or ".aiff" or ".aif" => AudioGeom,
            _ => FileGeom
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Returns the file name stem (without extension) for files, or the full name for folders.</summary>
public sealed class ProjectFileStemConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ProjectPanel.ProjectNode node)
            return value?.ToString() ?? "";

        if (node.IsFolder)
            return node.Name;

        var ext = Path.GetExtension(node.Name);
        if (string.IsNullOrEmpty(ext))
            return node.Name;

        var stem = Path.GetFileNameWithoutExtension(node.Name);
        return string.IsNullOrEmpty(stem) ? node.Name : stem;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Returns the file extension (e.g. ".cs") for files, or empty string for folders.</summary>
public sealed class ProjectFileExtConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ProjectPanel.ProjectNode node || node.IsFolder)
            return "";

        var ext = Path.GetExtension(node.Name);
        if (string.IsNullOrEmpty(ext))
            return "";

        var stem = Path.GetFileNameWithoutExtension(node.Name);
        return string.IsNullOrEmpty(stem) ? "" : ext;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
