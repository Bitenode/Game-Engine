using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Game_Engine.Core;
using Game_Engine.Core.Editor;
using Game_Engine.Core.Rendering;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Game_Engine.Views
{
    public partial class BuildSettingsWindow : Window
    {
        // ─── Scene build list ───

        /// <summary>Absolute paths of scenes in build order. Index 0 = startup scene.</summary>
        private readonly ObservableCollection<string> _buildScenes = new();

        public BuildSettingsWindow()
        {
            InitializeComponent();

            var proj = ProjectService.Current;
            if (proj != null)
            {
                ProductNameBox.Text = proj.Name;
                RefreshOutputPath();

                // Try to load saved settings for the currently selected platform
                if (!TryLoadBuildSettings())
                {
                    // No saved settings — auto-discover scenes
                    DiscoverProjectScenes(proj);
                }
            }

            // Scene list data
            SceneList.ItemsSource = _buildScenes;
            RefreshSceneListDisplay();
            _buildScenes.CollectionChanged += (_, __) => RefreshSceneListDisplay();

            // Scene buttons
            BtnAddScene.Click    += OnAddScene;
            BtnRemoveScene.Click += OnRemoveScene;
            BtnSceneUp.Click     += OnSceneUp;
            BtnSceneDown.Click   += OnSceneDown;

            // Update output path / architecture constraints when platform changes
            PlatformBox.SelectionChanged += (_, __) =>
            {
                ApplyPlatformConstraints();
                RefreshOutputPath();
                RefreshOpenInVisualStudioButton();
            };
            ToolTip.SetTip(PlatformBox,
                "Desktop: publish Engine.Player to the output folder below. " +
                "Android: zips game Data as Data.zip in APK assets (first-launch extract). " +
                "Xbox: UWP Dev Mode host (launches on console — not FullTrust Avalonia). Package type App or Game. " +
                "Xbox GDK: native PC host with XAudio2 / GameInput / XSAPI. See Docs/12_Build_Settings.md.");

            ProjectRenderingSettings.Load(ProjectService.Current);
            DeferredRenderingCheck.IsChecked = ProjectRenderingSettings.UseDeferredRendering;
            DeferredRenderingCheck.IsCheckedChanged += (_, __) =>
            {
                if (DeferredRenderingCheck.IsChecked is bool b)
                    ProjectRenderingSettings.Save(ProjectService.Current, b);
            };

            BtnBuild.Click       += OnBuildClicked;
            BtnBuildAndRun.Click += OnBuildAndRunClicked;
            BtnOpenInVS.Click    += OnOpenInVisualStudioClicked;
            BtnRunLocal.Click    += OnRunLocalClicked;
            BtnCancel.Click      += (_, __) => Close();

            ApplyPlatformConstraints();
            RefreshOpenInVisualStudioButton();
        }

        // ─── Helpers ───

        private string SelectedPlatform =>
            (PlatformBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Windows";

        private string SelectedArchitecture =>
            ArchArm64.IsChecked == true ? "ARM64" : "x64";

        private string SelectedConfiguration =>
            CfgDebug.IsChecked == true ? "Debug" : "Release";

        private string SelectedCompression =>
            (CompressionBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "None";

        private void RefreshOutputPath()
        {
            var proj = ProjectService.Current;
            if (proj == null) return;
            OutputFolderBox.Text = Path.Combine(proj.BuildsPath, SelectedPlatform);
        }

        private static bool IsXboxFamilyPlatform(string platform) =>
            string.Equals(platform, "Xbox", StringComparison.OrdinalIgnoreCase)
            || string.Equals(platform, "Xbox GDK", StringComparison.OrdinalIgnoreCase);

        /// <summary>Xbox / Xbox GDK packaging is x64-only; lock the architecture radios accordingly.</summary>
        private void ApplyPlatformConstraints()
        {
            var xboxFamily = IsXboxFamilyPlatform(SelectedPlatform);
            if (xboxFamily)
            {
                ArchX64.IsChecked = true;
                ArchArm64.IsChecked = false;
            }
            ArchArm64.IsEnabled = !xboxFamily;
            ArchX64.IsEnabled = true;

            var gdk = string.Equals(SelectedPlatform, "Xbox GDK", StringComparison.OrdinalIgnoreCase);
            var xboxUwp = string.Equals(SelectedPlatform, "Xbox", StringComparison.OrdinalIgnoreCase);
            XboxGameConfigSection.IsVisible = xboxFamily;
            XboxUwpDeployFields.IsVisible = xboxUwp;
            XboxGdkLiveFields.IsVisible = gdk;
        }

        private void RefreshOpenInVisualStudioButton()
        {
            var proj = ProjectService.Current;
            var isMsixXbox = string.Equals(SelectedPlatform, "Xbox", StringComparison.OrdinalIgnoreCase);
            var isGdk = string.Equals(SelectedPlatform, "Xbox GDK", StringComparison.OrdinalIgnoreCase);

            string? sln = null;
            if (proj != null && isMsixXbox)
                sln = XboxVisualStudioPackager.FindExistingSolution(Path.Combine(proj.BuildsPath, "Xbox"));
            else if (proj != null && isGdk)
                sln = XboxGdkPackager.FindExistingSolution(Path.Combine(proj.BuildsPath, "XboxGdk"));

            BtnOpenInVS.IsVisible = isMsixXbox || isGdk;
            BtnOpenInVS.IsEnabled = (isMsixXbox || isGdk) && !string.IsNullOrEmpty(sln) && File.Exists(sln);

            // UWP Xbox builds deploy via Visual Studio Remote Machine — no Avalonia layout Run Local.
            BtnRunLocal.IsVisible = false;
            BtnRunLocal.IsEnabled = false;
        }

        private void OnOpenInVisualStudioClicked(object? sender, RoutedEventArgs e)
        {
            var proj = ProjectService.Current;
            if (proj == null)
            {
                StatusText.Text = "No project open.";
                return;
            }

            string? sln = null;
            if (string.Equals(SelectedPlatform, "Xbox GDK", StringComparison.OrdinalIgnoreCase))
                sln = XboxGdkPackager.FindExistingSolution(Path.Combine(proj.BuildsPath, "XboxGdk"));
            else
                sln = XboxVisualStudioPackager.FindExistingSolution(Path.Combine(proj.BuildsPath, "Xbox"));

            if (string.IsNullOrEmpty(sln))
            {
                StatusText.Text = "No generated Visual Studio solution yet — build for this platform first.";
                return;
            }

            try
            {
                XboxVisualStudioPackager.OpenInVisualStudio(sln);
                StatusText.Text = $"Opened {Path.GetFileName(sln)} in Visual Studio.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Could not open Visual Studio: {ex.Message}";
                Log.Warning($"[Build] Open in Visual Studio failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Quick PC test: run the already-published layout player with external Data.
        /// Does not rebuild Assets or create an MSIX.
        /// </summary>
        private void OnRunLocalClicked(object? sender, RoutedEventArgs e)
        {
            var proj = ProjectService.Current;
            if (proj == null)
            {
                StatusText.Text = "No project open.";
                return;
            }

            var xboxOut = Path.Combine(proj.BuildsPath, "Xbox");
            var exe = Path.Combine(xboxOut, "layout", "Engine.Player.exe");
            var buildJson = Path.Combine(xboxOut, "layout", "Data", "build.json");
            if (!File.Exists(exe) || !File.Exists(buildJson))
            {
                StatusText.Text = "No Xbox layout yet — Build for Xbox once first.";
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"\"{buildJson}\"",
                    WorkingDirectory = Path.GetDirectoryName(exe),
                    UseShellExecute = true
                });
                StatusText.Text = "Launched local unpackaged player (first asset extract can take a while; later launches reuse cache).";
                Log.Info($"[Build] Run Local: {exe} {buildJson}");
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Run Local failed: {ex.Message}";
                Log.Warning($"[Build] Run Local failed: {ex.Message}");
            }
        }

        // ─── Saved settings persistence ───

        /// <summary>Path to the project-level build settings file.</summary>
        private static string? GetSettingsPath()
        {
            var proj = ProjectService.Current;
            if (proj == null) return null;
            return Path.Combine(proj.RootPath, "ProjectSettings", "build.json");
        }

        /// <summary>
        /// Load saved build settings from ProjectSettings/build.json and populate all
        /// UI fields. Returns true if settings were found and loaded.
        /// </summary>
        private bool TryLoadBuildSettings()
        {
            var proj = ProjectService.Current;
            if (proj == null) return false;

            var settingsPath = GetSettingsPath();
            if (settingsPath == null || !File.Exists(settingsPath)) return false;

            try
            {
                var json = File.ReadAllText(settingsPath);
                var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                // ── Player settings ──
                if (root.TryGetProperty("product", out var product))
                    ProductNameBox.Text = product.GetString() ?? "";
                if (root.TryGetProperty("company", out var company))
                    CompanyBox.Text = company.GetString() ?? "";
                if (root.TryGetProperty("version", out var version))
                    VersionBox.Text = version.GetString() ?? "1.0.0";

                // ── Platform ──
                if (root.TryGetProperty("platform", out var platform))
                {
                    var plat = platform.GetString() ?? "Windows";
                    // Legacy label
                    if (string.Equals(plat, "Windows (MSIX)", StringComparison.OrdinalIgnoreCase))
                        plat = "Xbox";
                    SelectComboBoxItem(PlatformBox, plat);
                }

                // ── Architecture ──
                if (root.TryGetProperty("architecture", out var arch))
                {
                    var archStr = arch.GetString() ?? "x64";
                    if (archStr.Equals("ARM64", StringComparison.OrdinalIgnoreCase))
                    { ArchArm64.IsChecked = true; ArchX64.IsChecked = false; }
                    else
                    { ArchX64.IsChecked = true; ArchArm64.IsChecked = false; }
                }

                // ── Configuration ──
                if (root.TryGetProperty("configuration", out var cfg))
                {
                    var cfgStr = cfg.GetString() ?? "Release";
                    if (cfgStr.Equals("Debug", StringComparison.OrdinalIgnoreCase))
                    { CfgDebug.IsChecked = true; CfgRelease.IsChecked = false; }
                    else
                    { CfgRelease.IsChecked = true; CfgDebug.IsChecked = false; }
                }

                // ── Resolution ──
                if (root.TryGetProperty("resolution", out var res))
                {
                    if (res.TryGetProperty("width", out var w)) ResWidth.Value = w.GetInt32();
                    if (res.TryGetProperty("height", out var h)) ResHeight.Value = h.GetInt32();
                    if (res.TryGetProperty("fullscreen", out var fs)) FullscreenCheck.IsChecked = fs.GetBoolean();
                }

                // ── Compression ──
                if (root.TryGetProperty("compression", out var comp))
                    SelectComboBoxItem(CompressionBox, comp.GetString() ?? "None");

                if (root.TryGetProperty("dedicatedServer", out var dedicated))
                    DedicatedServerCheck.IsChecked = dedicated.GetBoolean();
                if (root.TryGetProperty("icon", out var icon) && icon.ValueKind == JsonValueKind.String)
                    IconPathBox.Text = icon.GetString() ?? "";
                if (root.TryGetProperty("cookAssets", out var cook) && cook.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    CookAssetsCheck.IsChecked = cook.GetBoolean();
                if (root.TryGetProperty("androidTextures", out var androidTex) && androidTex.ValueKind == JsonValueKind.String
                    && Enum.TryParse<AndroidTextureMode>(androidTex.GetString(), ignoreCase: true, out var androidMode))
                    AndroidTexturesBox.SelectedIndex = (int)androidMode;
                if (root.TryGetProperty("failOnErrors", out var failOn) && failOn.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    FailOnErrorsCheck.IsChecked = failOn.GetBoolean();
                if (root.TryGetProperty("signCertificate", out var cert) && cert.ValueKind == JsonValueKind.String)
                    SignCertBox.Text = cert.GetString() ?? "";

                // ── Xbox Game Config / Live ──
                if (root.TryGetProperty("gdkScid", out var scid))
                    GdkScidBox.Text = scid.GetString() ?? "";
                if (root.TryGetProperty("gdkTitleId", out var titleId))
                    GdkTitleIdBox.Text = titleId.GetString() ?? "";
                if (root.TryGetProperty("gdkSandbox", out var sandbox))
                    GdkSandboxBox.Text = sandbox.GetString() ?? "XDKS.1";
                if (root.TryGetProperty("gcIdentityName", out var idName))
                    GcIdentityNameBox.Text = idName.GetString() ?? "";
                if (root.TryGetProperty("gcDisplayName", out var dispName))
                    GcDisplayNameBox.Text = dispName.GetString() ?? "";
                if (root.TryGetProperty("gcPublisherDisplay", out var pubDisp))
                    GcPublisherDisplayBox.Text = pubDisp.GetString() ?? "";
                if (root.TryGetProperty("gcDescription", out var desc))
                    GcDescriptionBox.Text = desc.GetString() ?? "";
                if (root.TryGetProperty("gcStoreId", out var storeId))
                    GcStoreIdBox.Text = storeId.GetString() ?? "";
                if (root.TryGetProperty("gcMsaAppId", out var msaAppId))
                    GcMsaAppIdBox.Text = msaAppId.GetString() ?? "";
                if (root.TryGetProperty("gcLogo150", out var logo150))
                    GcLogo150Box.Text = logo150.GetString() ?? "";
                if (root.TryGetProperty("gcLogo44", out var logo44))
                    GcLogo44Box.Text = logo44.GetString() ?? "";
                if (root.TryGetProperty("gcDeviceFamily", out var deviceFamily))
                    SelectComboBoxItem(GcDeviceFamilyBox, deviceFamily.GetString() ?? "PC");
                if (root.TryGetProperty("gcRemoteMachine", out var remoteMachine))
                    GcRemoteMachineBox.Text = remoteMachine.GetString() ?? "";
                if (root.TryGetProperty("xboxPackageKind", out var xboxKind))
                    SelectComboBoxItem(XboxPackageKindBox, XboxVisualStudioPackager.PackageKindName(
                        XboxVisualStudioPackager.ParsePackageKind(xboxKind.GetString())));
                else
                    SelectComboBoxItem(XboxPackageKindBox, "App");

                // ── Scenes ──
                if (root.TryGetProperty("scenes", out var scenes) && scenes.ValueKind == JsonValueKind.Array)
                {
                    _buildScenes.Clear();
                    foreach (var sceneEl in scenes.EnumerateArray())
                    {
                        var sceneName = sceneEl.GetString();
                        if (string.IsNullOrEmpty(sceneName)) continue;
                        var absPath = ResolveSceneName(proj, sceneName);
                        if (absPath != null && !_buildScenes.Contains(absPath))
                            _buildScenes.Add(absPath);
                    }
                }

                // ── Built timestamp info ──
                if (root.TryGetProperty("builtUtc", out var builtUtc))
                {
                    try
                    {
                        var dt = builtUtc.GetDateTime().ToLocalTime();
                        StatusText.Text = $"Last built: {dt:yyyy-MM-dd HH:mm}";
                    }
                    catch { }
                }

                // Refresh output path now that platform may have changed
                RefreshOutputPath();

                Log.Info($"[Build] Loaded saved build settings from {settingsPath}");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning($"[Build] Could not load build settings: {ex.Message}");
                return false;
            }
        }

        /// <summary>Save current UI values to ProjectSettings/build.json for next session.</summary>
        private void SaveBuildSettings(BuildInfo info, List<string> sceneOrder)
        {
            var settingsPath = GetSettingsPath();
            if (settingsPath == null) return;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);

                var obj = JsonSerializer.Serialize(new
                {
                    product       = info.ProductName,
                    company       = info.Company,
                    version       = info.Version,
                    platform      = info.Platform,
                    architecture  = info.Architecture,
                    configuration = info.Configuration,
                    scenes        = sceneOrder,
                    resolution    = new { width = info.Width, height = info.Height, fullscreen = info.Fullscreen },
                    compression   = info.Compression,
                    gdkScid            = info.GdkScid,
                    gdkTitleId         = info.GdkTitleId,
                    gdkSandbox         = info.GdkSandbox,
                    gcIdentityName     = info.GcIdentityName,
                    gcDisplayName      = info.GcDisplayName,
                    gcPublisherDisplay = info.GcPublisherDisplay,
                    gcDescription      = info.GcDescription,
                    gcStoreId          = info.GcStoreId,
                    gcMsaAppId         = info.GcMsaAppId,
                    gcLogo150          = info.GcLogo150,
                    gcLogo44           = info.GcLogo44,
                    gcDeviceFamily     = info.GcDeviceFamily,
                    gcRemoteMachine    = info.GcRemoteMachine,
                    xboxPackageKind    = info.XboxPackageKind,
                    dedicatedServer    = info.DedicatedServer,
                    icon               = info.IconPath,
                    cookAssets         = info.CookAssets,
                    androidTextures    = info.AndroidTextures.ToString(),
                    failOnErrors       = info.FailOnErrors,
                    signCertificate    = info.SignCertificate,
                    builtUtc           = DateTime.UtcNow
                }, new JsonSerializerOptions { WriteIndented = true });

                File.WriteAllText(settingsPath, obj);
            }
            catch { /* non-fatal */ }
        }

        /// <summary>
        /// Resolve a relative scene filename (e.g. "Main.scene") back to its absolute path
        /// by searching the project's Scenes folder.
        /// </summary>
        private static string? ResolveSceneName(Project proj, string sceneName)
        {
            if (!Directory.Exists(proj.ScenesPath)) return null;

            // Direct match in Scenes root
            var direct = Path.Combine(proj.ScenesPath, sceneName);
            if (File.Exists(direct)) return direct;

            // Search recursively for the filename
            try
            {
                var match = Directory.EnumerateFiles(proj.ScenesPath, sceneName, SearchOption.AllDirectories)
                                     .FirstOrDefault();
                if (match != null) return Path.GetFullPath(match);
            }
            catch { }

            return null;
        }

        /// <summary>Select a ComboBox item by its string content.</summary>
        private static void SelectComboBoxItem(ComboBox box, string content)
        {
            for (int i = 0; i < box.ItemCount; i++)
            {
                if (box.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Content?.ToString(), content, StringComparison.OrdinalIgnoreCase))
                {
                    box.SelectedIndex = i;
                    return;
                }
            }
        }

        // ─── Scene list management ───

        /// <summary>Auto-discover .scene files in project Scenes folder on first open.</summary>
        private void DiscoverProjectScenes(Project proj)
        {
            if (!Directory.Exists(proj.ScenesPath)) return;

            var files = Directory.GetFiles(proj.ScenesPath, "*.scene", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                if (!_buildScenes.Contains(f))
                    _buildScenes.Add(f);
            }
        }

        /// <summary>Get available scenes from the project that aren't in the build list yet.</summary>
        private List<string> GetAvailableScenes()
        {
            var proj = ProjectService.Current;
            if (proj == null || !Directory.Exists(proj.ScenesPath))
                return new List<string>();

            return Directory.GetFiles(proj.ScenesPath, "*.scene", SearchOption.AllDirectories)
                            .Where(f => !_buildScenes.Contains(f))
                            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                            .ToList();
        }

        /// <summary>Make the path project-relative for display.</summary>
        private string DisplayName(string absolutePath)
        {
            var proj = ProjectService.Current;
            if (proj != null && absolutePath.StartsWith(proj.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                var rel = absolutePath.Substring(proj.RootPath.Length)
                                      .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return rel;
            }
            return Path.GetFileName(absolutePath);
        }

        /// <summary>Rebuild the ListBox items with index numbers and startup badge.</summary>
        private void RefreshSceneListDisplay()
        {
            // Preserve selection
            var selIdx = SceneList.SelectedIndex;

            var items = new List<object>();
            for (int i = 0; i < _buildScenes.Count; i++)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

                // Index number
                row.Children.Add(new TextBlock
                {
                    Text = i.ToString(),
                    Width = 20,
                    Opacity = 0.6,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Right
                });

                // Scene name
                row.Children.Add(new TextBlock
                {
                    Text = DisplayName(_buildScenes[i]),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });

                // Startup badge on index 0
                if (i == 0)
                {
                    row.Children.Add(new TextBlock
                    {
                        Text = "STARTUP",
                        FontSize = 10,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = new SolidColorBrush(Color.Parse("#33C759")),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(6, 0, 0, 0)
                    });
                }

                items.Add(row);
            }

            SceneList.ItemsSource = items;

            // Restore selection
            if (selIdx >= 0 && selIdx < items.Count)
                SceneList.SelectedIndex = selIdx;
        }

        private async void OnAddScene(object? sender, RoutedEventArgs e)
        {
            var available = GetAvailableScenes();

            if (available.Count == 0)
            {
                // No scenes left to add — try file picker
                var dlg = new OpenFileDialog
                {
                    AllowMultiple = true,
                    Title = "Add Scenes to Build",
                    Filters = { new FileDialogFilter { Name = "Scene Files", Extensions = { "scene" } } }
                };

                var proj = ProjectService.Current;
                if (proj != null) dlg.Directory = proj.ScenesPath;

                var files = await dlg.ShowAsync(this);
                if (files != null)
                {
                    foreach (var f in files)
                    {
                        if (!_buildScenes.Contains(f))
                            _buildScenes.Add(f);
                    }
                }
                return;
            }

            // Show a picker with available project scenes
            var picker = new Window
            {
                Title = "Add Scene to Build",
                Width = 420,
                Height = 340,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false
            };

            var root = new StackPanel { Margin = new Thickness(14), Spacing = 8 };
            root.Children.Add(new TextBlock
            {
                Text = "Select scenes to add:",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var list = new ListBox
            {
                SelectionMode = SelectionMode.Multiple,
                MinHeight = 180,
                MaxHeight = 220
            };

            var displayNames = available.Select(f => DisplayName(f)).ToList();
            list.ItemsSource = displayNames;

            root.Children.Add(list);

            var btnRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 8, 0, 0)
            };

            var addBtn = new Button { Content = "Add Selected", Padding = new Thickness(14, 6) };
            var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(14, 6) };

            addBtn.Click += (_, __) =>
            {
                var indices = list.Selection.SelectedIndexes;
                foreach (var idx in indices)
                {
                    if (idx >= 0 && idx < available.Count && !_buildScenes.Contains(available[idx]))
                        _buildScenes.Add(available[idx]);
                }
                picker.Close();
            };
            cancelBtn.Click += (_, __) => picker.Close();

            btnRow.Children.Add(addBtn);
            btnRow.Children.Add(cancelBtn);
            root.Children.Add(btnRow);

            picker.Content = root;
            await picker.ShowDialog(this);
        }

        private void OnRemoveScene(object? sender, RoutedEventArgs e)
        {
            var idx = SceneList.SelectedIndex;
            if (idx < 0 || idx >= _buildScenes.Count) return;
            _buildScenes.RemoveAt(idx);

            // Select nearest item
            if (_buildScenes.Count > 0)
                SceneList.SelectedIndex = Math.Min(idx, _buildScenes.Count - 1);
        }

        private void OnSceneUp(object? sender, RoutedEventArgs e)
        {
            var idx = SceneList.SelectedIndex;
            if (idx <= 0 || idx >= _buildScenes.Count) return;
            _buildScenes.Move(idx, idx - 1);
            SceneList.SelectedIndex = idx - 1;
        }

        private void OnSceneDown(object? sender, RoutedEventArgs e)
        {
            var idx = SceneList.SelectedIndex;
            if (idx < 0 || idx >= _buildScenes.Count - 1) return;
            _buildScenes.Move(idx, idx + 1);
            SceneList.SelectedIndex = idx + 1;
        }

        // ─── Build logic ───

        private async void OnBuildClicked(object? sender, RoutedEventArgs e)
        {
            await RunBuild(launch: false);
        }

        private async void OnBuildAndRunClicked(object? sender, RoutedEventArgs e)
        {
            await RunBuild(launch: true);
        }

        private async Task RunBuild(bool launch)
        {
            var proj = ProjectService.Current;
            if (proj == null)
            {
                StatusText.Text = "No project open.";
                return;
            }

            if (_buildScenes.Count == 0)
            {
                StatusText.Text = "No scenes in build. Add at least one scene.";
                return;
            }

            // Lock UI
            BtnBuild.IsEnabled = false;
            BtnBuildAndRun.IsEnabled = false;
            BuildProgressPanel.IsVisible = true;
            BuildProgress.IsIndeterminate = false;
            BuildProgress.Value = 0;
            BuildProgressPercent.Text = "0%";

            var sceneCount = _buildScenes.Count;
            var buildHeadline =
                $"Building {SelectedConfiguration} for {SelectedPlatform} ({SelectedArchitecture}) — {sceneCount} scene{(sceneCount != 1 ? "s" : "")}";
            ReportBuildProgress(0, buildHeadline + "...");
            Log.Info($"[Build] Starting {SelectedConfiguration} build for {SelectedPlatform} ({SelectedArchitecture}) with {sceneCount} scene(s)...");

            try
            {
                var outDir = Path.Combine(proj.BuildsPath, SelectedPlatform);
                var scenePaths = _buildScenes.ToList();

                // Capture all UI values on the UI thread before entering Task.Run
                var buildInfo = new BuildInfo
                {
                    ProductName   = ProductNameBox.Text ?? "",
                    Company       = CompanyBox.Text ?? "",
                    Version       = VersionBox.Text ?? "1.0.0",
                    Platform      = SelectedPlatform,
                    Architecture  = SelectedArchitecture,
                    Configuration = SelectedConfiguration,
                    Compression   = SelectedCompression,
                    Width         = (int)(ResWidth.Value ?? 1920),
                    Height        = (int)(ResHeight.Value ?? 1080),
                    Fullscreen    = FullscreenCheck.IsChecked == true,
                    GdkScid            = GdkScidBox.Text ?? "",
                    GdkTitleId         = GdkTitleIdBox.Text ?? "",
                    GdkSandbox         = GdkSandboxBox.Text ?? "XDKS.1",
                    GcIdentityName     = GcIdentityNameBox.Text ?? "",
                    GcDisplayName      = GcDisplayNameBox.Text ?? "",
                    GcPublisherDisplay = GcPublisherDisplayBox.Text ?? "",
                    GcDescription      = GcDescriptionBox.Text ?? "",
                    GcStoreId          = GcStoreIdBox.Text ?? "",
                    GcMsaAppId         = GcMsaAppIdBox.Text ?? "",
                    GcLogo150          = GcLogo150Box.Text ?? "",
                    GcLogo44           = GcLogo44Box.Text ?? "",
                    GcDeviceFamily     = (GcDeviceFamilyBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "PC",
                    GcRemoteMachine    = GcRemoteMachineBox.Text ?? "",
                    XboxPackageKind    = XboxVisualStudioPackager.PackageKindName(
                        XboxVisualStudioPackager.ParsePackageKind(
                            (XboxPackageKindBox.SelectedItem as ComboBoxItem)?.Content?.ToString())),
                    IconPath           = IconPathBox.Text ?? "",
                    SignCertificate    = SignCertBox.Text ?? "",
                    CookAssets         = CookAssetsCheck.IsChecked == true,
                    AndroidTextures    = (AndroidTextureMode)Math.Clamp(AndroidTexturesBox.SelectedIndex, 0, (int)AndroidTextureMode.Uncompressed),
                    FailOnErrors       = FailOnErrorsCheck.IsChecked == true,
                    DedicatedServer    = DedicatedServerCheck.IsChecked == true
                };

                var progress = new Progress<(int Percent, string Message)>(p =>
                    ReportBuildProgress(p.Percent, p.Message));

                // ── Validate before anything is written ──
                ReportBuildProgress(2, "Validating project...");
                var (issues, collected) = await Task.Run(() =>
                {
                    var c = Directory.Exists(proj.AssetsPath) ? BuildAssetCollector.Collect(proj, scenePaths) : null;
                    return (ProjectValidator.ValidateForBuild(proj, scenePaths, c), c);
                });
                buildInfo.Collected = collected;
                int errorCount = issues.Count(i => i.Severity == ProjectValidator.Severity.Error);
                int warningCount = issues.Count - errorCount;
                foreach (var issue in issues)
                {
                    if (issue.Severity == ProjectValidator.Severity.Error) Log.Error("[Build] " + issue);
                    else Log.Warning("[Build] " + issue);
                }
                if (issues.Count > 0)
                    Log.Info($"[Build] Validation: {errorCount} error(s), {warningCount} warning(s).");
                if (errorCount > 0 && buildInfo.FailOnErrors)
                {
                    BuildProgress.Value = 0;
                    BuildProgressPercent.Text = "0%";
                    StatusText.Text = $"Build stopped: {errorCount} validation error(s), {warningCount} warning(s). See the Console.";
                    await ShowValidationSummaryAsync(issues, stopped: true);
                    return;
                }
                if (issues.Count > 0)
                    _ = ShowValidationSummaryAsync(issues, stopped: false);

                string? exePath = null;
                await Task.Run(() => exePath = PerformBuild(proj, outDir, scenePaths, buildInfo, progress));

                ReportBuildProgress(100, "Finishing...");

                if (_copyWarnings > 0)
                {
                    StatusText.Text = $"Build succeeded with {_copyWarnings} warning(s) — {DescribeBuildOutput(outDir, exePath)}";
                    Log.Warning($"[Build] Build succeeded with {_copyWarnings} file(s) skipped — output: {outDir}");
                }
                else
                {
                    StatusText.Text = $"Build succeeded — {DescribeBuildOutput(outDir, exePath)}";
                    Log.Info($"[Build] Build succeeded — output: {outDir}");
                }

                BuildProgressPercent.Text = "100%";
                RefreshOpenInVisualStudioButton();

                if (DedicatedServerCheck.IsChecked == true)
                    WriteDedicatedLaunchers(outDir, exePath);

                if (launch && string.Equals(buildInfo.Platform, "Xbox", StringComparison.OrdinalIgnoreCase))
                {
                    var sln = XboxVisualStudioPackager.FindExistingSolution(outDir);
                    if (!string.IsNullOrEmpty(sln) && File.Exists(sln))
                    {
                        StatusText.Text += " — Opening UWP solution for Xbox Remote Machine deploy...";
                        try { XboxVisualStudioPackager.OpenInVisualStudio(sln); }
                        catch (Exception openEx)
                        {
                            StatusText.Text += $" (open failed: {openEx.Message})";
                        }
                    }
                    else
                    {
                        StatusText.Text += " — Open Builds/Xbox/VisualStudio/*.sln in VS and Deploy to Remote Machine.";
                    }
                }
                else if (launch && !string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    StatusText.Text += " — Launching...";
                    Log.Info($"[Build] Launching {exePath}");
                    try
                    {
                        if (string.Equals(buildInfo.Platform, "Xbox GDK", StringComparison.OrdinalIgnoreCase)
                                 && exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            var args = new List<string>();
                            if (!string.IsNullOrWhiteSpace(buildInfo.GdkScid))
                                args.Add($"--scid={buildInfo.GdkScid.Trim()}");
                            args.Add("--test-tone=1");
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = exePath,
                                Arguments = string.Join(" ", args),
                                WorkingDirectory = Path.GetDirectoryName(exePath),
                                UseShellExecute = true
                            });
                        }
                        else if (exePath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = "adb",
                                Arguments = $"install -r \"{exePath}\"",
                                UseShellExecute = false,
                                CreateNoWindow = true
                            });
                        }
                        else
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = exePath,
                                WorkingDirectory = Path.GetDirectoryName(exePath),
                                UseShellExecute = true
                            });
                        }
                    }
                    catch (Exception launchEx)
                    {
                        StatusText.Text += $" (launch failed: {launchEx.Message})";
                        Log.Warning($"[Build] Launch failed: {launchEx.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                BuildProgress.Value = 0;
                BuildProgressPercent.Text = "0%";
                StatusText.Text = $"Build failed: {ex.Message}";
                Log.Error($"[Build] Build failed: {ex.Message}");
            }
            finally
            {
                BtnBuild.IsEnabled = true;
                BtnBuildAndRun.IsEnabled = true;
            }
        }

        /// <summary>Validation result list. Modal when the build was stopped, a plain window otherwise.</summary>
        private async Task ShowValidationSummaryAsync(List<ProjectValidator.Issue> issues, bool stopped)
        {
            int errors = issues.Count(i => i.Severity == ProjectValidator.Severity.Error);
            int warnings = issues.Count - errors;
            var header = stopped
                ? $"The build was stopped: {errors} error(s), {warnings} warning(s). Fix the errors, or untick \"Fail build on validation errors\" to build anyway."
                : $"Build validation: {errors} error(s), {warnings} warning(s). The build continued.";
            var list = new StackPanel { Spacing = 4 };
            foreach (var issue in issues.OrderByDescending(i => i.Severity))
            {
                list.Children.Add(new TextBlock
                {
                    Text = issue.ToString(),
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Foreground = issue.Severity == ProjectValidator.Severity.Error
                        ? Avalonia.Media.Brushes.OrangeRed
                        : Avalonia.Media.Brushes.Goldenrod
                });
            }
            var close = new Button { Content = "Close", MinWidth = 90, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
            var dlg = new Window
            {
                Title = stopped ? "Build Stopped" : "Build Validation",
                Width = 640,
                Height = 420,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new DockPanel
                {
                    Margin = new Avalonia.Thickness(14),
                    Children =
                    {
                        new TextBlock { Text = header, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Avalonia.Thickness(0, 0, 0, 10), [DockPanel.DockProperty] = Dock.Top },
                        new Border { [DockPanel.DockProperty] = Dock.Bottom, Child = close, Margin = new Avalonia.Thickness(0, 10, 0, 0) },
                        new ScrollViewer { Content = list }
                    }
                }
            };
            close.Click += (_, __) => dlg.Close();
            if (stopped) await dlg.ShowDialog(this);
            else dlg.Show(this);
        }

        /// <summary>Update the determinate progress bar and status line (UI thread).</summary>
        private void ReportBuildProgress(int percent, string message)
        {
            percent = Math.Clamp(percent, 0, 100);
            void apply()
            {
                BuildProgressPanel.IsVisible = true;
                BuildProgress.IsIndeterminate = false;
                BuildProgress.Value = percent;
                BuildProgressPercent.Text = $"{percent}%";
                StatusText.Text = percent >= 100
                    ? message
                    : $"[{percent}%] {message}";
            }

            if (Dispatcher.UIThread.CheckAccess())
                apply();
            else
                Dispatcher.UIThread.Post(apply);
        }

        private static void Report(
            IProgress<(int Percent, string Message)>? progress,
            int percent,
            string message)
        {
            progress?.Report((percent, message));
        }

        /// <summary>All UI values captured on the UI thread before Task.Run.</summary>
        private struct BuildInfo
        {
            public string ProductName, Company, Version;
            public string IconPath, SignCertificate;
            public bool CookAssets, FailOnErrors, DedicatedServer;
            public AndroidTextureMode AndroidTextures;
            public BuildAssetCollector.Result? Collected;
            public string Platform, Architecture, Configuration, Compression;
            public int Width, Height;
            public bool Fullscreen;
            public string GdkScid, GdkTitleId, GdkSandbox;
            public string GcIdentityName, GcDisplayName, GcPublisherDisplay, GcDescription;
            public string GcStoreId, GcMsaAppId, GcLogo150, GcLogo44, GcDeviceFamily, GcRemoteMachine;
            public string XboxPackageKind;
        }

        /// <summary>Returns true if <paramref name="path"/> is a sideloadable Windows app package (.msix, .msixbundle, or .appx).</summary>
        private static bool IsWindowsAppPackagePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.EndsWith(".msix", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".appx", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Map Build Settings platform + architecture choices to a .NET Runtime Identifier.
        /// </summary>
        private static string GetRuntimeIdentifier(string platform, string architecture)
        {
            var arch = architecture.Equals("ARM64", StringComparison.OrdinalIgnoreCase) ? "arm64" : "x64";
            return platform switch
            {
                "macOS"            => $"osx-{arch}",
                "Linux"            => $"linux-{arch}",
                "Android"          => architecture.Equals("ARM64", StringComparison.OrdinalIgnoreCase) ? "android-arm64" : "android-x64",
                "Xbox"             => $"win-{arch}",
                "Xbox GDK"         => $"win-{arch}",
                _                  => $"win-{arch}"   // Windows (unpackaged)
            };
        }

        private static string GetTargetFramework(string platform) =>
            platform switch
            {
                "Xbox"           => "net9.0-windows10.0.19041.0",
                "Xbox GDK"       => "net9.0-windows10.0.19041.0",
                "Android"        => "net9.0-android35.0",
                "macOS"          => "net9.0",
                "Linux"          => "net9.0",
                _                => "net9.0-windows"   // Windows (unpackaged): NAudio output needs a Windows TFM
            };

        /// <summary>
        /// Locate the Engine.Player.csproj relative to this editor project.
        /// </summary>
        private static string FindPlayerCsproj()
        {
            // The editor exe sits inside Game-Engine/bin/... — walk up to workspace root
            var dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8; i++)
            {
                var candidate = Path.Combine(dir, "Engine.Player", "Engine.Player.csproj");
                if (File.Exists(candidate)) return candidate;
                var parent = Directory.GetParent(dir)?.FullName;
                if (parent == null || parent == dir) break;
                dir = parent;
            }

            // Fallback: check relative to the project file itself
            var editorCsproj = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Game_Engine.csproj");
            if (File.Exists(editorCsproj))
            {
                var editorDir = Path.GetDirectoryName(Path.GetFullPath(editorCsproj))!;
                var wsRoot = Path.GetDirectoryName(editorDir)!;
                var candidate2 = Path.Combine(wsRoot, "Engine.Player", "Engine.Player.csproj");
                if (File.Exists(candidate2)) return candidate2;
            }

            throw new FileNotFoundException(
                "Could not find Engine.Player/Engine.Player.csproj. " +
                "Make sure the Engine.Player project exists as a sibling to Game-Engine/.");
        }

        /// <summary>
        /// Locate Engine.Player.Android.csproj (Android-only host) next to Engine.Player.
        /// </summary>
        private static string FindPlayerAndroidCsproj()
        {
            var dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8; i++)
            {
                var candidate = Path.Combine(dir, "Engine.Player.Android", "Engine.Player.Android.csproj");
                if (File.Exists(candidate)) return candidate;
                var parent = Directory.GetParent(dir)?.FullName;
                if (parent == null || parent == dir) break;
                dir = parent;
            }

            var editorCsproj = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Game_Engine.csproj");
            if (File.Exists(editorCsproj))
            {
                var editorDir = Path.GetDirectoryName(Path.GetFullPath(editorCsproj))!;
                var wsRoot = Path.GetDirectoryName(editorDir)!;
                var candidate2 = Path.Combine(wsRoot, "Engine.Player.Android", "Engine.Player.Android.csproj");
                if (File.Exists(candidate2)) return candidate2;
            }

            throw new FileNotFoundException(
                "Could not find Engine.Player.Android/Engine.Player.Android.csproj. " +
                "Make sure the Android player project exists next to Engine.Player/.");
        }

        /// <summary>
        /// Full build pipeline: compile scripts -> dotnet publish -> package assets + Data.
        /// Returns a path to the primary output for launch (unpackaged exe, Windows app package, or APK) when present.
        /// </summary>
        private string? PerformBuild(
            Project proj,
            string outDir,
            List<string> scenePaths,
            BuildInfo info,
            IProgress<(int Percent, string Message)>? progress = null)
        {
            if (IsXboxFamilyPlatform(info.Platform) && !OperatingSystem.IsWindows())
                throw new Exception("Xbox packaging must be run on Windows.");

            if (string.Equals(info.Platform, "Android", StringComparison.OrdinalIgnoreCase))
                return PerformBuildAndroid(proj, outDir, scenePaths, info, progress);

            if (string.Equals(info.Platform, "Xbox GDK", StringComparison.OrdinalIgnoreCase))
                return PerformBuildXboxGdk(proj, outDir, scenePaths, info, progress);

            var isXbox = string.Equals(info.Platform, "Xbox", StringComparison.OrdinalIgnoreCase);
            if (isXbox)
                return PerformBuildXboxUwp(proj, outDir, scenePaths, info, progress);

            _copyWarnings = 0;
            Directory.CreateDirectory(outDir);

            var publishDir = outDir;
            Directory.CreateDirectory(publishDir);

            var rid = GetRuntimeIdentifier(info.Platform, info.Architecture);
            var tfm = GetTargetFramework(info.Platform);
            var dataDir = Path.Combine(publishDir, "Data");
            Directory.CreateDirectory(dataDir);
            BuildContentStager.CleanStaleOutputs(dataDir);

            // ── Step 1: Compile user scripts ──
            Report(progress, 5, "Compiling user scripts...");
            Log.Info("[Build] Step 1/6: Compiling user scripts...");
            CompilePlayerScripts(dataDir, info.Configuration == "Release");

            // ── Step 2: dotnet publish Engine.Player (often the longest step) ──
            Report(progress, 15, $"Publishing Engine.Player ({tfm}, {rid})...");
            Log.Info($"[Build] Step 2/6: Publishing Engine.Player ({tfm}, {rid}, {info.Configuration})...");
            var playerCsproj = FindPlayerCsproj();
            RunDotnetPublish(playerCsproj,
                $"publish \"{playerCsproj}\" -c {info.Configuration} -f {tfm} -r {rid} --self-contained --force -o \"{publishDir}\""
                + PublishMetadataArgs(proj, info, rid));

            // Scripts were compiled against the editor assembly; make sure they also bind against the player's.
            VerifyScriptsAgainstPlayer(Path.Combine(publishDir, "Engine.Player.dll"), authoritative: true);

            // ── Step 3: Package only assets referenced by scenes in this build ──
            Report(progress, 60, "Collecting assets used by build scenes...");
            Log.Info("[Build] Step 3/6: Copying scene-referenced assets to Data/Assets...");
            var collected = info.Collected;
            if (collected == null && Directory.Exists(proj.AssetsPath))
                collected = BuildAssetCollector.Collect(proj, scenePaths);
            if (collected != null)
                LogAssetReport(collected, Path.Combine(outDir, "BuildAssetsReport.txt"));
            StageDesktopAssets(proj, dataDir, collected, info, progress);

            Report(progress, 80, "Staging scenes and input bindings...");
            Log.Info("[Build] Step 4/6: Staging scenes...");
            BuildContentStager.StageScenes(scenePaths, dataDir, collected?.PathRemap ?? new Dictionary<string, string>());
            CopyInputBindings(proj, dataDir);

            if (info.CookAssets && collected != null)
            {
                Report(progress, 84, "Cooking meshes...");
                Log.Info("[Build] Step 5/6: Cooking meshes...");
                CookMeshes(proj, dataDir, collected, progress);
            }

            Report(progress, 92, "Writing build manifest...");
            Log.Info("[Build] Step 6/6: Writing build manifest...");
            var sceneOrder = WriteDataManifest(dataDir, scenePaths, info);
            SaveBuildSettings(info, sceneOrder);

            var exePath = FinalizeExecutable(publishDir, rid, info);
            return exePath != null && File.Exists(exePath) ? exePath : null;
        }

        /// <summary>Product metadata, version and icon for the published player (MSBuild global properties).</summary>
        private static string PublishMetadataArgs(Project proj, BuildInfo info, string rid)
        {
            static string Esc(string v) => v.Replace("\"", "").Replace(";", "%3B").Replace(",", "%2C").Trim();
            var sb = new System.Text.StringBuilder();
            var informational = string.IsNullOrWhiteSpace(info.Version) ? "1.0.0" : info.Version.Trim();
            var numeric = NumericVersion(informational);
            sb.Append($" -p:Version={numeric} -p:AssemblyVersion={numeric}.0 -p:FileVersion={numeric}.0");
            sb.Append($" \"-p:InformationalVersion={Esc(informational)}\"");
            if (!string.IsNullOrWhiteSpace(info.ProductName))
                sb.Append($" \"-p:Product={Esc(info.ProductName)}\" \"-p:AssemblyTitle={Esc(info.ProductName)}\"");
            if (!string.IsNullOrWhiteSpace(info.Company))
                sb.Append($" \"-p:Company={Esc(info.Company)}\"");
            var icon = ResolveIcon(proj, info.IconPath);
            if (icon != null && rid.StartsWith("win", StringComparison.OrdinalIgnoreCase))
                sb.Append($" \"-p:ApplicationIcon={icon}\"");
            return sb.ToString();
        }

        /// <summary>First three numeric components of a version string ("1.2-beta" → "1.2.0").</summary>
        internal static string NumericVersion(string version)
        {
            var parts = new List<int>();
            foreach (var piece in version.Split('.'))
            {
                var digits = new string(piece.TakeWhile(char.IsDigit).ToArray());
                if (digits.Length == 0 || !int.TryParse(digits, out var n)) break;
                parts.Add(Math.Clamp(n, 0, 65534));
                if (parts.Count == 3) break;
            }
            while (parts.Count < 3) parts.Add(0);
            if (parts.All(p => p == 0)) parts[0] = 1;
            return string.Join(".", parts);
        }

        private static string? ResolveIcon(Project proj, string? iconPath)
        {
            if (string.IsNullOrWhiteSpace(iconPath)) return null;
            var full = Path.IsPathRooted(iconPath) ? iconPath : Path.Combine(proj.RootPath, iconPath);
            if (!File.Exists(full) || !full.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                _copyWarnings++;
                Log.Warning($"[Build] Icon '{iconPath}' is not an existing .ico file; the default icon is used.");
                return null;
            }
            return Path.GetFullPath(full);
        }

        /// <summary>
        /// Rename the published Engine.Player executable to the product name and sign it when a certificate
        /// is configured. Returns the executable path.
        /// </summary>
        private static string? FinalizeExecutable(string publishDir, string rid, BuildInfo info)
        {
            bool windows = rid.StartsWith("win", StringComparison.OrdinalIgnoreCase);
            string ext = windows ? ".exe" : "";
            var original = Path.Combine(publishDir, "Engine.Player" + ext);
            if (!File.Exists(original))
            {
                // A previous build already renamed it and publish produced nothing new: keep whatever is there.
                return null;
            }
            var name = GameIdentity.SanitizeExecutableName(info.ProductName, "Engine.Player");
            var target = Path.Combine(publishDir, name + ext);
            if (!string.Equals(target, original, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.Exists(target)) { MakeWritable(target); File.Delete(target); }
                    File.Move(original, target);
                    Log.Info($"[Build] Executable: {Path.GetFileName(target)}");
                }
                catch (Exception ex)
                {
                    _copyWarnings++;
                    Log.Warning($"[Build] Could not rename the executable to '{Path.GetFileName(target)}': {ex.Message}");
                    target = original;
                }
            }
            if (windows && !string.IsNullOrWhiteSpace(info.SignCertificate))
                TrySign(target, info.SignCertificate.Trim());
            return target;
        }

        /// <summary>signtool sign (SHA-256, RFC 3161 timestamp). Failures are build warnings, not errors.</summary>
        private static void TrySign(string file, string certificate)
        {
            var signtool = FindSignTool();
            if (signtool == null)
            {
                _copyWarnings++;
                Log.Warning("[Build] Code signing skipped: signtool.exe was not found (install the Windows SDK).");
                return;
            }
            string certArgs;
            if (File.Exists(certificate))
            {
                var pwd = Environment.GetEnvironmentVariable("GE_SIGN_PASSWORD");
                certArgs = $"/f \"{certificate}\"" + (string.IsNullOrEmpty(pwd) ? "" : $" /p \"{pwd}\"");
            }
            else
            {
                certArgs = $"/sha1 {certificate.Replace(" ", "")}";
            }
            var psi = new ProcessStartInfo
            {
                FileName = signtool,
                Arguments = $"sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 {certArgs} \"{file}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            try
            {
                using var proc = Process.Start(psi)!;
                var output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode == 0) Log.Info($"[Build] Signed {Path.GetFileName(file)}.");
                else
                {
                    _copyWarnings++;
                    Log.Warning($"[Build] Code signing failed (exit {proc.ExitCode}): {output.Trim()}");
                }
            }
            catch (Exception ex)
            {
                _copyWarnings++;
                Log.Warning("[Build] Code signing failed: " + ex.Message);
            }
        }

        private static string? FindSignTool()
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    var p = Path.Combine(dir.Trim(), "signtool.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            var kits = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "bin");
            if (!Directory.Exists(kits)) return null;
            return Directory.EnumerateDirectories(kits)
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(d => Path.Combine(d, "x64", "signtool.exe"))
                .FirstOrDefault(File.Exists);
        }

        /// <summary>Compile-check the player scripts against the player's engine assembly (see <see cref="ScriptCompiler.VerifyAgainstPlayerAssembly"/>).</summary>
        /// <param name="authoritative">
        /// True when <paramref name="playerAssembly"/> was just published by this build (failures stop the build).
        /// A locally built player may be older than the engine sources, so its failures are only warnings.
        /// </param>
        private static void VerifyScriptsAgainstPlayer(string? playerAssembly, bool authoritative = false)
        {
            var roots = ScriptCompiler.GetProjectScriptRoots().ToList();
            if (roots.Count == 0) return;
            if (string.IsNullOrEmpty(playerAssembly) || !File.Exists(playerAssembly))
            {
                Log.Info("[Build] Player API check skipped: no Engine.Player.dll to check against for this target.");
                return;
            }
            var check = ScriptCompiler.VerifyAgainstPlayerAssembly(roots, playerAssembly);
            if (check.Success)
            {
                Log.Info("[Build] Player API check passed.");
                return;
            }
            var message = "Scripts use editor-only engine API that does not exist in the game player. "
                          + "Move that code into an editor extension or wrap it in #if !PLAYER:\n" + check.ErrorText;
            if (authoritative) throw new Exception(message);
            _copyWarnings++;
            Log.Warning($"[Build] {message}\n(Checked against {playerAssembly}; rebuild Engine.Player if it is out of date.)");
        }

        /// <summary>Engine.Player.dll from a local build of the player project, for targets that do not publish it.</summary>
        private static string? FindBuiltPlayerAssembly()
        {
            try
            {
                var csproj = FindPlayerCsproj();
                var bin = Path.Combine(Path.GetDirectoryName(csproj)!, "bin");
                if (!Directory.Exists(bin)) return null;
                return Directory.EnumerateFiles(bin, "Engine.Player.dll", SearchOption.AllDirectories)
                    .Where(p => p.Replace('\\', '/').Contains("/net9.0/", StringComparison.OrdinalIgnoreCase) || p.Contains("net9.0" + Path.DirectorySeparatorChar))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            }
            catch { return null; }
        }

        /// <summary>Assets.dll from the collected files, files from outside the project and (optionally) cooked textures.</summary>
        private void PackAssets(Project proj, string dataDir, BuildAssetCollector.Result? collected, BuildInfo info,
            IProgress<(int Percent, string Message)>? progress, bool cookTextures, int progressMin = 60, int progressMax = 80)
        {
            var dllPath = Path.Combine(dataDir, "Assets.dll");
            if (File.Exists(dllPath)) { MakeWritable(dllPath); File.Delete(dllPath); }
            if (collected == null) return;

            var entries = BuildContentStager.PakEntries(collected, proj.AssetsPath);
            if (cookTextures)
            {
                Report(progress, progressMin, "Compressing textures...");
                var existing = new HashSet<string>(entries.Select(e => e.Entry), StringComparer.OrdinalIgnoreCase);
                var cacheRoot = Path.Combine(proj.RootPath, "Library", "Cooked", "Textures");
                var cooked = BuildContentStager.CookTextures(collected, proj.AssetsPath, cacheRoot, existing,
                    m => Report(progress, progressMin, m));
                entries.AddRange(cooked);
                if (cooked.Count > 0)
                    Log.Info($"[Build] {cooked.Count} compressed texture(s) added to Assets.dll.");
            }

            if (entries.Count == 0)
            {
                Log.Info("[Build] No asset files referenced by build scenes — skipping Assets.dll.");
                return;
            }
            CreateAssetPak(dllPath, entries, info.Compression, progress, progressMin, progressMax);
            Log.Info($"[Build] Assets.dll created ({new FileInfo(dllPath).Length / 1024.0 / 1024.0:F1} MB) from {entries.Count} file(s)"
                     + (collected.External.Count > 0 ? $", {collected.External.Count} from outside the project." : "."));
        }

        /// <summary>
        /// Android Assets.dll. With Cook Assets on and Android Textures not Uncompressed, material images get KTX2
        /// sidecars (ETC2 always, ASTC when astcenc is installed) and material-only sources are left out; the player
        /// resolves a missing image to its <c>.etc2.ktx2</c>. The cook summary is appended to the asset report.
        /// </summary>
        private void PackAndroidAssets(Project proj, string dataDir, BuildAssetCollector.Result? collected, BuildInfo info,
            IProgress<(int Percent, string Message)>? progress, string reportPath)
        {
            var dllPath = Path.Combine(dataDir, "Assets.dll");
            if (File.Exists(dllPath)) { MakeWritable(dllPath); File.Delete(dllPath); }
            if (collected == null) return;

            var entries = BuildContentStager.PakEntries(collected, proj.AssetsPath);
            var report = new MobileCookReport();
            if (!info.CookAssets)
            {
                report.Encoder = "none (Cook Assets is off; source images ship as-is)";
            }
            else
            {
                Report(progress, 22, "Compressing textures for Android...");
                var options = new MobileCookOptions
                {
                    Mode = info.AndroidTextures,
                    LinearProject = ProjectQualitySettings.Authored.ColorSpace == RenderColorSpace.Linear,
                    ProjectRoot = proj.RootPath,
                };
                var cacheRoot = Path.Combine(proj.RootPath, "Library", "Cooked", "Android");
                var cooked = MobileTextureCooker.CookTextures(collected, proj.AssetsPath, cacheRoot, options, report,
                    m => Report(progress, 22, m));
                if (cooked.Count > 0)
                {
                    var existing = new HashSet<string>(entries.Select(e => e.Entry), StringComparer.OrdinalIgnoreCase);
                    cooked = cooked.Where(c => !existing.Contains(c.Entry)).ToList();
                    entries = BuildContentStager.DropSourcesReplacedByCooked(entries, cooked, collected,
                        MobileTextureCompression.GetEtc2SidecarPath, out int dropped);
                    report.Details.Insert(0, $"{dropped} material-only source image(s) replaced by their .etc2.ktx2 (images also used by UI, terrain or sky keep their source).");
                    Log.Info($"[Build] Android textures: {cooked.Count} KTX2 file(s) added; {dropped} source image(s) replaced.");
                }
            }
            Log.Info($"[Build] Android texture encoder: {report.Encoder} (setting: {MobileTextureCooker.Describe(info.AndroidTextures)}).");
            try
            {
                File.AppendAllLines(reportPath, new[] { "", $"Android Textures setting: {MobileTextureCooker.Describe(info.AndroidTextures)}" }
                    .Concat(report.ToReportLines()));
            }
            catch (Exception ex)
            {
                Log.Warning($"[Build] Could not append texture cooking to the asset report: {ex.Message}");
            }

            if (entries.Count == 0)
            {
                Log.Info("[Build] No asset files referenced by build scenes — skipping Assets.dll.");
                return;
            }
            CreateAssetPak(dllPath, entries, info.Compression, progress, 30, 40);
            Log.Info($"[Build] Assets.dll created ({new FileInfo(dllPath).Length / 1024.0 / 1024.0:F1} MB) from {entries.Count} file(s)"
                     + (collected.External.Count > 0 ? $", {collected.External.Count} from outside the project." : "."));
        }

        private static void LogAssetReport(BuildAssetCollector.Result collected, string reportPath)
        {
            try
            {
                var groups = BuildAssetCollector.WriteReport(collected, reportPath);
                Log.Info($"[Build] Asset report (why each file ships): {reportPath}");
                foreach (var g in groups.Take(8))
                    Log.Info($"[Build]   {FormatBytes(g.Bytes),10}  {g.Files,5} file(s)  {g.Reason}");
            }
            catch (Exception ex)
            {
                Log.Warning($"[Build] Could not write the asset report: {ex.Message}");
            }
        }

        /// <summary>
        /// Desktop builds ship assets as loose files under <c>Data/Assets</c>, so the player starts without
        /// unpacking anything. With cooking on, material images that have a compressed <c>.dds</c> ship only the <c>.dds</c>.
        /// </summary>
        private void StageDesktopAssets(Project proj, string dataDir, BuildAssetCollector.Result? collected, BuildInfo info,
            IProgress<(int Percent, string Message)>? progress)
        {
            var pakPath = Path.Combine(dataDir, "Assets.dll");
            if (File.Exists(pakPath)) { MakeWritable(pakPath); File.Delete(pakPath); }
            if (collected == null) return;

            var entries = BuildContentStager.PakEntries(collected, proj.AssetsPath);
            if (info.CookAssets)
            {
                Report(progress, 60, "Compressing textures...");
                var existing = new HashSet<string>(entries.Select(e => e.Entry), StringComparer.OrdinalIgnoreCase);
                var cacheRoot = Path.Combine(proj.RootPath, "Library", "Cooked", "Textures");
                var cooked = BuildContentStager.CookTextures(collected, proj.AssetsPath, cacheRoot, existing,
                    m => Report(progress, 60, m));
                entries = BuildContentStager.DropSourcesReplacedByDds(entries, cooked, collected, out int dropped);
                if (cooked.Count > 0)
                    Log.Info($"[Build] {cooked.Count} compressed texture(s) staged; {dropped} source image(s) replaced by their .dds.");
            }

            var lastReportUtc = DateTime.MinValue;
            long copied = BuildContentStager.StageLooseAssets(entries, dataDir, (i, count, done, total) =>
            {
                var now = DateTime.UtcNow;
                if (i != count && (now - lastReportUtc).TotalMilliseconds < 250) return;
                lastReportUtc = now;
                int pct = 62 + (int)(16.0 * done / Math.Max(1, total));
                Report(progress, Math.Min(78, pct), $"Copying assets ({i}/{count}, {FormatBytes(done)} / {FormatBytes(total)})...");
            });
            Log.Info($"[Build] Data/Assets staged: {entries.Count} file(s), {FormatBytes(copied)} copied (unchanged files skipped)"
                     + (collected.External.Count > 0 ? $", {collected.External.Count} from outside the project." : "."));
        }

        private static void CookMeshes(Project proj, string dataDir, BuildAssetCollector.Result collected, IProgress<(int Percent, string Message)>? progress)
        {
            var summary = BuildContentStager.CookMeshes(collected.Files, proj.RootPath, dataDir, m => Report(progress, 86, m));
            if (summary.Meshes > 0 || summary.MeshesFailed > 0)
                Log.Info($"[Build] Cooked {summary.Meshes} mesh(es)" + (summary.MeshesFailed > 0 ? $", {summary.MeshesFailed} left for the player to import." : "."));
        }

        /// <summary>
        /// Stage Engine.Player.XboxUwp (real UWP) with game Data for Xbox Dev Mode Remote Machine deploy.
        /// Does not publish Avalonia FullTrust Engine.Player — Xbox rejects that app model.
        /// </summary>
        private string? PerformBuildXboxUwp(
            Project proj,
            string outDir,
            List<string> scenePaths,
            BuildInfo info,
            IProgress<(int Percent, string Message)>? progress = null)
        {
            _copyWarnings = 0;
            Directory.CreateDirectory(outDir);

            var dataDir = Path.Combine(outDir, "Data");
            Directory.CreateDirectory(dataDir);

            BuildContentStager.CleanStaleOutputs(dataDir);
            Report(progress, 5, "Compiling user scripts (Xbox UWP)...");
            CompilePlayerScripts(dataDir, info.Configuration == "Release");
            VerifyScriptsAgainstPlayer(FindBuiltPlayerAssembly());

            // Assets named by the scenes, by the project's scripts and by the data files those load,
            // plus the scenes themselves with absolute paths rewritten for the package.
            Report(progress, 20, "Staging assets and scenes (Xbox UWP)...");
            var staged = XboxContentStager.Stage(proj, scenePaths, dataDir,
                message => Report(progress, 35, message), info.Collected);
            if (info.CookAssets && info.Collected != null)
                CookMeshes(proj, dataDir, info.Collected, progress);
            Log.Info($"[Build] Xbox content: {staged.ProjectFiles} project file(s), {staged.ExternalFiles} external, "
                     + $"{staged.TexturesBaked} texture(s) compressed, {staged.StaleFilesRemoved} stale file(s) removed.");
            _copyWarnings += staged.Unresolved.Count + staged.Undecodable.Count;
            try
            {
                Game_Engine.Core.Component.UI.DefaultFontGenerator.Generate(
                    Path.Combine(dataDir, "Assets", "Standard Assets", "Fonts"));
            }
            catch (Exception ex)
            {
                Log.Warning("[Build] Default font bake failed: " + ex.Message);
            }

            Report(progress, 60, "Writing manifest...");
            CopyInputBindings(proj, dataDir);
            var sceneOrder = WriteDataManifest(dataDir, scenePaths, info);
            SaveBuildSettings(info, sceneOrder);

            Report(progress, 75, "Staging Engine.Player.XboxUwp and building package...");
            var result = XboxVisualStudioPackager.GenerateAndBuild(new XboxVisualStudioPackager.Options(
                XboxOutDir: outDir,
                DataDir: dataDir,
                ProjectRootPath: proj.RootPath,
                ProductName: info.ProductName,
                Company: info.Company,
                Version: info.Version,
                IdentityName: info.GcIdentityName,
                DisplayName: info.GcDisplayName,
                PublisherDisplayName: info.GcPublisherDisplay,
                Description: info.GcDescription,
                RemoteMachine: info.GcRemoteMachine,
                Configuration: info.Configuration,
                Progress: progress,
                PackageKind: info.XboxPackageKind));

            Report(progress, 98, "Xbox UWP package ready for Remote Machine deploy...");
            return result.SolutionPath;
        }

        /// <summary>
        /// Overwrite a staged file even when an earlier copy was marked read-only.
        /// Asset packs often ship that way, and <see cref="File.Copy(string, string, bool)"/>
        /// then throws "Access to the path is denied" on the next build.
        /// </summary>
        static void CopyReplacing(string src, string dest)
        {
            MakeWritable(dest);
            File.Copy(src, dest, overwrite: true);
            MakeWritable(dest);
        }

        static void MakeWritable(string path)
        {
            if (!File.Exists(path)) return;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }

        private static string DescribeBuildOutput(string outDir, string? primaryOutput)
        {
            if (!string.IsNullOrEmpty(primaryOutput) && primaryOutput.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                return Path.GetFileName(primaryOutput) + " (Xbox UWP — Deploy via VS Remote Machine)";
            if (!string.IsNullOrEmpty(primaryOutput) && IsWindowsAppPackagePath(primaryOutput))
                return Path.GetFileName(primaryOutput);
            if (!string.IsNullOrEmpty(primaryOutput) && primaryOutput.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                return Path.GetFileName(primaryOutput);
            return outDir;
        }

        /// <summary>
        /// Stage Engine.Player.Gdk, write Partner Center identity, MSBuild Gaming.Desktop.x64.
        /// Fails clearly when the Microsoft GDK is not installed.
        /// </summary>
        private string? PerformBuildXboxGdk(
            Project proj,
            string outDir,
            List<string> scenePaths,
            BuildInfo info,
            IProgress<(int Percent, string Message)>? progress = null)
        {
            _copyWarnings = 0;
            Directory.CreateDirectory(outDir);

            if (!XboxGdkPackager.IsGdkInstalled())
            {
                throw new Exception(
                    "Microsoft GDK was not found. Install the GDK (sets the GameDK environment variable) " +
                    "and Visual Studio Gaming.* platforms. See Engine.Player.Gdk/README.md. " +
                    "Xbox Live (XSAPI) is not packed into Assets.dll.");
            }

            // Still produce Data/ for future content streaming next to the GDK host.
            var dataDir = Path.Combine(outDir, "Data");
            Directory.CreateDirectory(dataDir);

            BuildContentStager.CleanStaleOutputs(dataDir);

            Report(progress, 5, "Compiling user scripts (Xbox GDK)...");
            CompilePlayerScripts(dataDir, info.Configuration == "Release");
            VerifyScriptsAgainstPlayer(FindBuiltPlayerAssembly());

            Report(progress, 15, "Collecting scene-referenced assets (Xbox GDK)...");
            var collected = info.Collected;
            if (collected == null && Directory.Exists(proj.AssetsPath))
                collected = BuildAssetCollector.Collect(proj, scenePaths);
            PackAssets(proj, dataDir, collected, info, progress, cookTextures: info.CookAssets, 15, 35);

            BuildContentStager.StageScenes(scenePaths, dataDir, collected?.PathRemap ?? new Dictionary<string, string>());
            CopyInputBindings(proj, dataDir);
            if (info.CookAssets && collected != null)
                CookMeshes(proj, dataDir, collected, progress);
            var sceneOrder = WriteDataManifest(dataDir, scenePaths, info);
            SaveBuildSettings(info, sceneOrder);

            Report(progress, 40, "Building Engine.Player.Gdk (XAudio2 / GameInput / XSAPI)...");
            var result = XboxGdkPackager.GenerateAndBuild(new XboxGdkPackager.Options(
                XboxGdkOutDir: outDir,
                ProjectRootPath: proj.RootPath,
                ProductName: info.ProductName,
                Company: info.Company,
                Version: info.Version,
                Scid: info.GdkScid,
                TitleId: info.GdkTitleId,
                Sandbox: info.GdkSandbox,
                Configuration: info.Configuration,
                IdentityName: info.GcIdentityName,
                DisplayName: info.GcDisplayName,
                PublisherDisplayName: info.GcPublisherDisplay,
                Description: info.GcDescription,
                StoreId: info.GcStoreId,
                MsaAppId: info.GcMsaAppId,
                Logo150: info.GcLogo150,
                Logo44: info.GcLogo44,
                TargetDeviceFamily: info.GcDeviceFamily,
                Progress: progress));

            return result.OutputExePath;
        }

        private string? PerformBuildAndroid(
            Project proj,
            string outDir,
            List<string> scenePaths,
            BuildInfo info,
            IProgress<(int Percent, string Message)>? progress = null)
        {
            _copyWarnings = 0;
            Directory.CreateDirectory(outDir);

            var tempRoot = Path.Combine(Path.GetTempPath(), "EnginePlayerAndroid_" + Guid.NewGuid().ToString("N"));
            var dataDir = Path.Combine(tempRoot, "Data");
            Directory.CreateDirectory(dataDir);

            try
            {
                Report(progress, 5, "Compiling user scripts (Android)...");
                Log.Info("[Build] Step 1/5: Compiling user scripts (Android)...");
                CompilePlayerScripts(dataDir, info.Configuration == "Release");
                VerifyScriptsAgainstPlayer(FindBuiltPlayerAssembly());

                Report(progress, 20, "Collecting assets used by build scenes (Android)...");
                Log.Info("[Build] Step 2/5: Packaging scene-referenced assets and scenes (Android)...");
                var collected = info.Collected;
                if (collected == null && Directory.Exists(proj.AssetsPath))
                    collected = BuildAssetCollector.Collect(proj, scenePaths);
                if (collected != null)
                    LogAssetReport(collected, Path.Combine(outDir, "BuildAssetsReport.txt"));
                // Mobile GPUs do not sample BC: Android cooks ASTC/ETC2 KTX2 sidecars instead (or ships sources).
                PackAndroidAssets(proj, dataDir, collected, info, progress, Path.Combine(outDir, "BuildAssetsReport.txt"));

                BuildContentStager.StageScenes(scenePaths, dataDir, collected?.PathRemap ?? new Dictionary<string, string>());
                CopyInputBindings(proj, dataDir);
                if (info.CookAssets && collected != null)
                    CookMeshes(proj, dataDir, collected, progress);

                Report(progress, 35, "Writing build manifest and Data.zip...");
                var sceneOrder = WriteDataManifest(dataDir, scenePaths, info);
                SaveBuildSettings(info, sceneOrder);

                var zipPath = Path.Combine(tempRoot, "player_data.zip");
                if (File.Exists(zipPath)) File.Delete(zipPath);
                ZipFile.CreateFromDirectory(dataDir, zipPath);

                var rid = GetRuntimeIdentifier(info.Platform, info.Architecture);
                var androidCsproj = FindPlayerAndroidCsproj();
                Report(progress, 45, $"Publishing Engine.Player.Android ({rid})...");
                Log.Info($"[Build] Step 3/5: Publishing Engine.Player.Android (net9.0-android35.0, {rid})...");
                RunDotnetPublish(androidCsproj,
                    $"publish \"{androidCsproj}\" -c {info.Configuration} -f net9.0-android35.0 -r {rid} --self-contained " +
                    $"-p:EnginePlayerZipPath=\"{zipPath}\" -o \"{outDir}\"");

                Report(progress, 95, "Locating APK...");
                var apk = FindFirstFile(outDir, "*.apk");
                return apk;
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); }
                catch { /* best-effort */ }
            }
        }

        private void CompilePlayerScripts(string dataDir, bool optimized)
        {
            var scriptRoots = ScriptCompiler.GetProjectScriptRoots().ToList();
            if (scriptRoots.Count == 0)
            {
                Log.Info("[Build] No script roots — skipping script compilation.");
                return;
            }

            var dllOut = Path.Combine(dataDir, "GameScripts.dll");
            var compileResult = ScriptCompiler.CompileToDll(
                scriptRoots, dllOut,
                assemblyName: "GameScripts",
                optimized: optimized,
                playerBuild: true);

            if (!compileResult.Success)
                throw new Exception($"Script compilation failed:\n{compileResult.ErrorText}");

            if (compileResult.FileCount > 0)
                Log.Info($"[Build] Compiled {compileResult.FileCount} script(s) → GameScripts.dll");
            else
                Log.Info("[Build] No user scripts found — skipping script compilation.");
        }

        static void CopyInputBindings(Project proj, string dataDir)
        {
            var srcDir = Path.Combine(proj.RootPath, "ProjectSettings");
            var dstDir = Path.Combine(dataDir, "ProjectSettings");

            var inputSrc = Path.Combine(srcDir, "input.bindings.json");
            if (File.Exists(inputSrc))
            {
                Directory.CreateDirectory(dstDir);
                CopyReplacing(inputSrc, Path.Combine(dstDir, "input.bindings.json"));
                Log.Info("[Build] Copied input.bindings.json");
            }

            var renderSrc = Path.Combine(srcDir, "rendering.json");
            if (File.Exists(renderSrc))
            {
                Directory.CreateDirectory(dstDir);
                CopyReplacing(renderSrc, Path.Combine(dstDir, "rendering.json"));
                Log.Info("[Build] Copied rendering.json");
            }

            foreach (var extra in new[] { "physics.layers.json", "physics.json", "audio.mixer.json", "primitives.library.json" })
            {
                var src = Path.Combine(srcDir, extra);
                if (!File.Exists(src)) continue;
                Directory.CreateDirectory(dstDir);
                CopyReplacing(src, Path.Combine(dstDir, extra));
                Log.Info("[Build] Copied " + extra);
            }
        }

        private List<string> WriteDataManifest(string dataDir, List<string> scenePaths, BuildInfo info)
        {
            var sceneOrder = scenePaths.Select(p => Path.GetFileName(p)).ToList();
            var manifest = JsonSerializer.Serialize(new
            {
                product       = info.ProductName,
                company       = info.Company,
                version       = info.Version,
                platform      = info.Platform,
                architecture  = info.Architecture,
                configuration = info.Configuration,
                scenes        = sceneOrder,
                startupScene  = sceneOrder.Count > 0 ? sceneOrder[0] : null,
                resolution = new
                {
                    width      = info.Width,
                    height     = info.Height,
                    fullscreen = info.Fullscreen
                },
                compression = info.Compression,
                xboxPackageKind = string.Equals(info.Platform, "Xbox", StringComparison.OrdinalIgnoreCase)
                    ? XboxVisualStudioPackager.PackageKindName(
                        XboxVisualStudioPackager.ParsePackageKind(info.XboxPackageKind))
                    : null,
                builtUtc    = DateTime.UtcNow,
                // Written last: the player refuses to load GameScripts.dll / Assets.dll that do not match.
                hashes      = BuildContentStager.ComputeHashes(dataDir)
            }, new JsonSerializerOptions { WriteIndented = true });

            File.WriteAllText(Path.Combine(dataDir, "build.json"), manifest);
            return sceneOrder;
        }

        private static void RunDotnetPublish(string playerCsproj, string arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();

            if (proc.ExitCode != 0)
            {
                var combined = (stdout + "\n" + stderr).Trim();
                var errorLines = combined.Split('\n')
                    .Where(l => l.Contains("error ", StringComparison.OrdinalIgnoreCase))
                    .Take(10);
                var errorSummary = string.Join("\n", errorLines);
                if (string.IsNullOrWhiteSpace(errorSummary))
                    errorSummary = combined.Length > 800 ? combined[..800] + "..." : combined;

                throw new Exception($"dotnet publish failed (exit code {proc.ExitCode}):\n{errorSummary}");
            }

            Log.Info("[Build] dotnet publish completed successfully.");
        }

        private static string? FindFirstFile(string root, string pattern)
        {
            try
            {
                return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static int _copyWarnings;

        /// <summary>
        /// Create a ZIP archive (Assets.dll) from (source file, entry path under Assets) pairs.
        /// Entries are written in order, so a cooked <c>.dds</c> appended after its image is never older than it.
        /// </summary>
        private void CreateAssetPak(
            string pakPath,
            IReadOnlyList<(string Source, string Entry)> entries,
            string compression,
            IProgress<(int Percent, string Message)>? progress,
            int progressMin,
            int progressMax)
        {
            var files = entries.Where(e => File.Exists(e.Source)).ToList();
            long totalBytes = 0;
            foreach (var (file, _) in files)
            {
                try { totalBytes += new FileInfo(file).Length; }
                catch { /* skip size probe failures */ }
            }

            var defaultLevel = ResolveZipCompression(compression);
            Log.Info($"[Build] Packaging {files.Count} asset file(s) ({FormatBytes(totalBytes)}) with {defaultLevel}...");

            using var archive = ZipFile.Open(pakPath, ZipArchiveMode.Create);
            long doneBytes = 0;
            var lastReportUtc = DateTime.MinValue;
            for (int i = 0; i < files.Count; i++)
            {
                var (file, entryName) = files[i];
                long fileLen = 0;
                try { fileLen = new FileInfo(file).Length; } catch { }

                try
                {
                    using var srcStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var level = ShouldStoreUncompressed(entryName) ? CompressionLevel.NoCompression : defaultLevel;
                    var entry = archive.CreateEntry(entryName, level);
                    using var entryStream = entry.Open();
                    srcStream.CopyTo(entryStream);
                }
                catch (Exception ex)
                {
                    _copyWarnings++;
                    Log.Warning($"[Build] Could not pack '{entryName}': {ex.Message}");
                }

                doneBytes += fileLen;
                var now = DateTime.UtcNow;
                var isLast = i == files.Count - 1;
                if (isLast || (now - lastReportUtc).TotalMilliseconds >= 250)
                {
                    lastReportUtc = now;
                    var span = Math.Max(1, progressMax - progressMin);
                    var pct = progressMin;
                    if (totalBytes > 0)
                        pct = progressMin + (int)(span * (double)doneBytes / totalBytes);
                    else if (files.Count > 0)
                        pct = progressMin + (int)(span * (double)(i + 1) / files.Count);
                    pct = Math.Min(progressMax, pct);
                    Report(progress, pct,
                        $"Packaging assets ({i + 1}/{files.Count}, {FormatBytes(doneBytes)} / {FormatBytes(totalBytes)})...");
                }
            }
        }

        private static CompressionLevel ResolveZipCompression(string? compression) =>
            string.Equals(compression, "None", StringComparison.OrdinalIgnoreCase)
                ? CompressionLevel.NoCompression
                : CompressionLevel.Fastest; // LZ4/LZMA UI options map to fast deflate for now

        private static bool ShouldStoreUncompressed(string entryName)
        {
            var ext = Path.GetExtension(entryName);
            return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".7z", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".rar", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".pak", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".fbx", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".glb", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".basis", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ktx", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ktx2", StringComparison.OrdinalIgnoreCase);
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:F0} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            return $"{mb / 1024.0:F2} GB";
        }

        static void WriteDedicatedLaunchers(string outDir, string? exePath)
        {
            try
            {
                string exe = !string.IsNullOrWhiteSpace(exePath) ? Path.GetFileName(exePath) : "Engine.Player.exe";
                string bat = Path.Combine(outDir, "RunDedicatedServer.bat");
                File.WriteAllText(bat,
                    "@echo off\r\n" +
                    "cd /d \"%~dp0\"\r\n" +
                    $"\"{exe}\" --dedicated --port 7777 Data\\build.json %*\r\n");
                string sh = Path.Combine(outDir, "RunDedicatedServer.sh");
                File.WriteAllText(sh,
                    "#!/usr/bin/env bash\n" +
                    "cd \"$(dirname \"$0\")\"\n" +
                    $"./{Path.GetFileNameWithoutExtension(exe)} --dedicated --port 7777 Data/build.json \"$@\"\n");
                Log.Info("[Build] Wrote dedicated server launchers (RunDedicatedServer.bat / .sh).");
            }
            catch (Exception ex)
            {
                Log.Warning("[Build] Could not write dedicated launchers: " + ex.Message);
            }
        }

        private static void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var file in Directory.GetFiles(src))
            {
                var dest = Path.Combine(dst, Path.GetFileName(file));
                try
                {
                    // Read with FileShare.ReadWrite so we can copy files the renderer has open
                    using var srcStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var dstStream = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
                    srcStream.CopyTo(dstStream);
                }
                catch (Exception ex)
                {
                    _copyWarnings++;
                    Log.Warning($"[Build] Could not copy '{Path.GetFileName(file)}': {ex.Message}");
                }
            }
            foreach (var dir in Directory.GetDirectories(src))
                CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
        }
    }
}
