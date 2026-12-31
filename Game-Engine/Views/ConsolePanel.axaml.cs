using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;
using Game_Engine.Core;
using Game_Engine.Core.Editor;

namespace Game_Engine.Views;

public partial class ConsolePanel : UserControl
{
    // Roslyn / C# compiler format (drive-rooted path, allowing spaces in directory names):
    //   C:\Users\Me\Proj\Assets\Foo.cs(42,15): error CS1002
    private static readonly Regex RxRoslynDrive = new(
        @"(?<path>[A-Za-z]:[\\/][^\r\n<>|""*?:()]+?\.(?:cs|shader|glsl|hlsl))\s*\(\s*(?<line>\d+)(?:\s*,\s*(?<col>\d+)(?:\s*,\s*\d+\s*,\s*\d+)?)?\s*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Roslyn / C# compiler format (relative or bare path):
    //   Path/Foo.cs(42,15): error CS...  or  File.cs(12,5)
    private static readonly Regex RxRoslynRelative = new(
        @"(?<path>[^\s<>|""*?:()\[\]'`]+?\.(?:cs|shader|glsl|hlsl))\s*\(\s*(?<line>\d+)(?:\s*,\s*(?<col>\d+)(?:\s*,\s*\d+\s*,\s*\d+)?)?\s*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // .NET stack trace format:
    //   at MyGame.Player.Update() in C:\Path\Foo.cs:line 42
    private static readonly Regex RxStackTrace = new(
        @"(?:^|[\s(])in\s+(?<path>(?:[A-Za-z]:[\\/])?(?:(?!\bin\s+)[^\r\n<>|""*?:])+?\.(?:cs|shader|glsl|hlsl)):line\s+(?<line>\d+)(?:\s*,\s*(?<col>\d+))?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Compact format (drive-rooted):
    //   C:\Path\Foo.cs:42  or  C:\Path\Foo.cs:42:8
    private static readonly Regex RxCompactDrive = new(
        @"(?<path>[A-Za-z]:[\\/][^\r\n<>|""*?:()]+?\.(?:cs|shader|glsl|hlsl)):(?<line>\d+)(?::(?<col>\d+))?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Compact format (relative or bare):
    //   Foo.cs:42  or  Assets/Scripts/MyScript.cs:18:4  or  Water.shader:30
    private static readonly Regex RxCompactRelative = new(
        @"(?<path>[^\s<>|""*?:()\[\]'`]+?\.(?:cs|shader|glsl|hlsl)):(?<line>\d+)(?::(?<col>\d+))?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex[] SourceLocationRegexes =
    {
        RxRoslynDrive,
        RxRoslynRelative,
        RxStackTrace,
        RxCompactDrive,
        RxCompactRelative
    };

    /// <summary>
    /// Parse a C# / shader source file location from a console message or stack trace.
    /// Supports Roslyn (<c>Path/Foo.cs(42,15)</c>), .NET stack traces (<c>in C:\Path\Foo.cs:line 42</c>),
    /// and compact (<c>Foo.cs:42</c> / <c>Foo.cs:42:10</c>) formats.
    /// </summary>
    public static bool TryParseSourceLocation(string? message, out string filePath, out int line, out int column)
    {
        filePath = string.Empty;
        line = 0;
        column = 0;
        if (string.IsNullOrWhiteSpace(message))
            return false;

        foreach (var rx in SourceLocationRegexes)
        {
            var m = rx.Match(message);
            if (!m.Success) continue;

            var rawPath = m.Groups["path"].Value.Trim().Trim('"', '\'', '[', ']', '(', ')');
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            if (!int.TryParse(m.Groups["line"].Value, out int parsedLine) || parsedLine < 1) continue;

            int parsedCol = 1;
            var colGroup = m.Groups["col"];
            if (colGroup.Success && int.TryParse(colGroup.Value, out int c) && c >= 1)
                parsedCol = c;

            filePath = rawPath;
            line = parsedLine;
            column = parsedCol;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolve a parsed source path against the current project root (or <paramref name="projectRootOverride"/>),
    /// searching common script/shader asset folders when given a bare filename.
    /// </summary>
    public static string? ResolveSourcePath(string? parsedPath, string? projectRootOverride = null)
    {
        if (string.IsNullOrWhiteSpace(parsedPath))
            return null;

        var normalized = parsedPath.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
        {
            try
            {
                var full = Path.GetFullPath(normalized);
                if (File.Exists(full)) return full;
            }
            catch { }
        }

        var root = !string.IsNullOrWhiteSpace(projectRootOverride)
            ? projectRootOverride
            : ProjectService.Current?.RootPath;

        if (!string.IsNullOrWhiteSpace(root))
        {
            var candidates = new[]
            {
                Path.Combine(root, normalized),
                Path.Combine(root, "Assets", normalized),
                Path.Combine(root, "Assets", "Scripts", normalized),
                Path.Combine(root, "Assets", "Shaders", normalized),
                Path.Combine(root, "Packages", normalized)
            };

            foreach (var c in candidates)
            {
                try
                {
                    var full = Path.GetFullPath(c);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }

            // Bare filename fallback: search Assets and Packages recursively.
            var fileName = Path.GetFileName(normalized);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                foreach (var sub in new[] { "Assets", "Packages" })
                {
                    var searchRoot = Path.Combine(root, sub);
                    if (!Directory.Exists(searchRoot)) continue;
                    try
                    {
                        var hit = Directory.EnumerateFiles(searchRoot, fileName, SearchOption.AllDirectories)
                            .FirstOrDefault();
                        if (!string.IsNullOrWhiteSpace(hit))
                            return Path.GetFullPath(hit);
                    }
                    catch { }
                }
            }
        }

        try
        {
            var fallback = Path.GetFullPath(normalized);
            if (File.Exists(fallback)) return fallback;
        }
        catch { }

        return null;
    }

    public ObservableCollection<ConsoleRow> VisibleLogs { get; } = new();

    // The console shares the UI thread with the game loop. Rebuilding the whole
    // visible list per log line made every message cost O(n) layout work, so appends
    // are incremental, the buffer is capped, and autoscroll is coalesced per tick.
    bool _scrollQueued;
    bool _countsQueued;
    readonly Dictionary<(LogSeverity, string), ConsoleRow> _collapsed = new();

    public ConsolePanel()
    {
        InitializeComponent();
        DataContext = this;
        ConsoleLogStore.EnsureHooked();

        AttachedToVisualTree += (_, __) =>
        {
            ConsoleLogStore.Appended -= AppendLog;
            ConsoleLogStore.Appended += AppendLog;
            ConsoleLogStore.Reset -= RebuildVisibleLogs;
            ConsoleLogStore.Reset += RebuildVisibleLogs;
            ChkCollapse.IsChecked = EditorSettings.ConsoleCollapse;
            ChkErrorPause.IsChecked = EditorSettings.ConsoleErrorPause;
            RebuildVisibleLogs();
        };
        DetachedFromVisualTree += (_, __) =>
        {
            ConsoleLogStore.Appended -= AppendLog;
            ConsoleLogStore.Reset -= RebuildVisibleLogs;
        };

        Input.KeyUp += Input_OnKeyUp;
        RunButton.Click += Run_Click;
        BtnClear.Click += (_, __) => ClearConsoleContent();
        AddHandler(KeyDownEvent, OnConsolePanelKeyDown, RoutingStrategies.Tunnel);
        BtnCopy.Click += (_, __) => CopySelectedLine();
        FilterText.TextChanged += (_, __) =>
        {
            BtnClearSearch.IsVisible = !string.IsNullOrEmpty(FilterText.Text);
            RebuildVisibleLogs();
        };
        BtnClearSearch.Click += (_, __) =>
        {
            FilterText.Text = string.Empty;
            FilterText.Focus();
        };
        ActualThemeVariantChanged += (_, __) => RebuildVisibleLogs();
        ChkInfo.IsCheckedChanged += (_, __) => RebuildVisibleLogs();
        ChkWarn.IsCheckedChanged += (_, __) => RebuildVisibleLogs();
        ChkError.IsCheckedChanged += (_, __) => RebuildVisibleLogs();
        ChkSuccess.IsCheckedChanged += (_, __) => RebuildVisibleLogs();
        ChkDebug.IsCheckedChanged += (_, __) => RebuildVisibleLogs();
        ChkCollapse.IsCheckedChanged += (_, __) =>
        {
            bool on = ChkCollapse.IsChecked == true;
            if (EditorSettings.ConsoleCollapse == on) return;
            EditorSettings.ConsoleCollapse = on;
            SaveSettingsQuietly();
            RebuildVisibleLogs();
        };
        ChkErrorPause.IsCheckedChanged += (_, __) =>
        {
            bool on = ChkErrorPause.IsChecked == true;
            if (EditorSettings.ConsoleErrorPause == on) return;
            EditorSettings.ConsoleErrorPause = on;
            SaveSettingsQuietly();
        };

        List.SelectionChanged += (_, __) => UpdateDetails();
        List.DoubleTapped += OnListDoubleTapped;

        var openSourceItem = new MenuItem { Header = "Open Source" };
        openSourceItem.Click += (_, __) => TryOpenSelectedSource();
        var copyItem = new MenuItem { Header = "Copy Selected" };
        copyItem.Click += (_, __) => CopySelectedLine();
        var listMenu = new ContextMenu { ItemsSource = new object[] { openSourceItem, copyItem } };
        listMenu.Opening += (sender, args) =>
        {
            openSourceItem.IsEnabled = List.SelectedItem is ConsoleRow row
                && TryFindSourceLocation(row.Item, out _, out _, out _);
        };
        List.ContextMenu = listMenu;

        RebuildVisibleLogs();
        Log.Info("Console ready. Type 'help' for commands. Double-click a line with a .cs/.shader path to open the editor.");
    }

    static void SaveSettingsQuietly()
    {
        try { EditorSettings.Save(); } catch { /* best effort */ }
    }

    /// <summary>Clear all stored lines (e.g. when entering play mode).</summary>
    public static void ClearAllPanels()
    {
        Dispatcher.UIThread.Post(ConsoleLogStore.Clear);
    }

    void ClearConsoleContent() => ConsoleLogStore.Clear();

    private void OnConsolePanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.Key != Key.L) return;
        ClearConsoleContent();
        e.Handled = true;
    }

    bool Collapse => ChkCollapse.IsChecked == true;

    void AppendLog(LogItem item)
    {
        QueueCountsUpdate();
        if (!PassesFilter(item))
            return;

        if (Collapse)
        {
            var key = ConsoleRow.CollapseKey(item);
            if (_collapsed.TryGetValue(key, out var existing))
            {
                existing.Count++;
                existing.Item = item;
                if (ReferenceEquals(List.SelectedItem, existing)) UpdateDetails();
                return;
            }
            var row = new ConsoleRow(item);
            _collapsed[key] = row;
            VisibleLogs.Add(row);
        }
        else
        {
            VisibleLogs.Add(new ConsoleRow(item));
        }

        if (ChkAutoScroll.IsChecked != true || _scrollQueued)
            return;

        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            if (VisibleLogs.Count > 0)
                List.ScrollIntoView(VisibleLogs[^1]);
        }, DispatcherPriority.Background);
    }

    bool PassesFilter(LogItem item)
    {
        if (!SeverityVisible(item.Severity)) return false;
        var q = (FilterText.Text ?? "").Trim();
        return q.Length == 0
            || (item.Message?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0;
    }

    bool SeverityVisible(LogSeverity s) => s switch
    {
        LogSeverity.Info => ChkInfo.IsChecked == true,
        LogSeverity.Warning => ChkWarn.IsChecked == true,
        LogSeverity.Error => ChkError.IsChecked == true,
        LogSeverity.Success => ChkSuccess.IsChecked == true,
        LogSeverity.Debug => ChkDebug.IsChecked == true,
        _ => true
    };

    void RebuildVisibleLogs()
    {
        var selected = (List.SelectedItem as ConsoleRow)?.Item;
        VisibleLogs.Clear();
        _collapsed.Clear();
        bool collapse = Collapse;
        ConsoleRow? reselect = null;
        foreach (var item in ConsoleLogStore.Items)
        {
            if (!PassesFilter(item)) continue;
            ConsoleRow row;
            if (collapse)
            {
                var key = ConsoleRow.CollapseKey(item);
                if (_collapsed.TryGetValue(key, out var existing))
                {
                    existing.Count++;
                    existing.Item = item;
                    row = existing;
                }
                else
                {
                    row = new ConsoleRow(item);
                    _collapsed[key] = row;
                    VisibleLogs.Add(row);
                }
            }
            else
            {
                row = new ConsoleRow(item);
                VisibleLogs.Add(row);
            }
            if (selected != null && ReferenceEquals(item, selected)) reselect = row;
        }
        if (reselect != null) List.SelectedItem = reselect;
        UpdateCounts();
        UpdateDetails();
    }

    void QueueCountsUpdate()
    {
        if (_countsQueued) return;
        _countsQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _countsQueued = false;
            UpdateCounts();
        }, DispatcherPriority.Background);
    }

    void UpdateCounts()
    {
        ChkInfo.Content = $"Info {ConsoleLogStore.Count(LogSeverity.Info)}";
        ChkWarn.Content = $"Warn {ConsoleLogStore.Count(LogSeverity.Warning)}";
        ChkError.Content = $"Error {ConsoleLogStore.Count(LogSeverity.Error)}";
        ChkSuccess.Content = $"OK {ConsoleLogStore.Count(LogSeverity.Success)}";
        ChkDebug.Content = $"Debug {ConsoleLogStore.Count(LogSeverity.Debug)}";
    }

    void UpdateDetails()
    {
        if (List.SelectedItem is not ConsoleRow row)
        {
            DetailsHost.IsVisible = false;
            DetailsText.Text = "";
            return;
        }
        DetailsHost.IsVisible = true;
        DetailsText.Text = FormatDetails(row);
    }

    internal static string FormatDetails(ConsoleRow row)
    {
        var li = row.Item;
        var sb = new StringBuilder();
        sb.Append('[').Append(li.Timestamp.ToString("HH:mm:ss")).Append("] ").Append(li.Severity);
        if (row.Count > 1) sb.Append("  ×").Append(row.Count);
        sb.AppendLine();
        sb.AppendLine(li.Message);
        if (li.ContextName != null)
            sb.AppendLine().Append("Context: ").Append(li.ContextName)
              .AppendLine(li.Context != null ? "  (double-click to select)" : "  (destroyed)");
        if (!string.IsNullOrWhiteSpace(li.StackTrace))
            sb.AppendLine().AppendLine("Stack trace:").Append(li.StackTrace!.TrimEnd());
        return sb.ToString();
    }

    private static bool TryFindSourceLocation(LogItem li, out string filePath, out int line, out int column)
    {
        if (TryParseSourceLocation(li.Message, out filePath, out line, out column))
            return true;
        if (!string.IsNullOrWhiteSpace(li.StackTrace)
            && TryParseSourceLocation(li.StackTrace, out filePath, out line, out column))
            return true;
        filePath = string.Empty;
        line = 0;
        column = 0;
        return false;
    }

    private bool TryOpenSelectedSource()
    {
        if (List.SelectedItem is not ConsoleRow row) return false;
        return TryOpenSourceForLogItem(row.Item);
    }

    private bool TryOpenSourceForLogItem(LogItem li)
    {
        var win = this.GetVisualRoot() as Window;
        if (TryFindSourceLocation(li, out var parsedPath, out var line, out var column))
        {
            var resolved = ResolveSourcePath(parsedPath);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                if (win is MainWindow mw)
                    mw.OpenSourceLocation(resolved, line, column);
                else
                    ScriptEditorWindow.OpenAtLine(win, resolved, line);
                return true;
            }
        }

        return ConsoleLogNavigation.TryOpenFromMessage(li.Message ?? "", win)
            || (li.StackTrace != null && ConsoleLogNavigation.TryOpenFromMessage(li.StackTrace, win));
    }

    private void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (List.SelectedItem is not ConsoleRow row) return;
        var li = row.Item;
        if (li.Context is { } go && SceneEditOps.IsInScene(go))
        {
            SelectionService.Set(go);
            SelectionService.RequestFrame(go);
            e.Handled = true;
            return;
        }
        if (TryOpenSourceForLogItem(li))
            e.Handled = true;
    }

    private void Run_Click(object? sender, RoutedEventArgs e) => RunCommand();

    private void Input_OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            RunCommand();
            e.Handled = true;
        }
    }

    private void RunCommand()
    {
        var text = Input.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text)) return;

        ProcessCommand(text);
        Input.Text = string.Empty;
    }

    private void ProcessCommand(string line)
    {
        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;

        switch (parts[0].ToLowerInvariant())
        {
            case "help":
                Log.Info("Commands:");
                Log.Info("  clear                      - clear the console");
                Log.Info("  log info <msg>            - info line");
                Log.Info("  log warn <msg>            - warning line");
                Log.Info("  log error <msg>           - error line");
                Log.Info("  log success <msg>         - success line");
                Log.Info("  log debug <msg>           - debug line");
                break;

            case "clear":
                ClearConsoleContent();
                break;

            case "log":
                if (parts.Length < 3)
                {
                    Log.Warning("Usage: log <info|warn|error|success|debug> <message>");
                    break;
                }
                var lvl = parts[1].ToLowerInvariant();
                var msg = parts[2];
                switch (lvl)
                {
                    case "info": Log.Info(msg); break;
                    case "warn":
                    case "warning": Log.Warning(msg); break;
                    case "error": Log.Error(msg); break;
                    case "success": Log.Success(msg); break;
                    case "debug": Log.Debug(msg); break;
                    default: Log.Warning($"Unknown level '{lvl}'."); break;
                }
                break;

            default:
                Log.Warning($"Unknown command '{parts[0]}'. Type 'help'.");
                break;
        }
    }

    private async void CopySelectedLine()
    {
        if (List.SelectedItem is not ConsoleRow row) return;
        var li = row.Item;
        var txt = $"[{li.Timestamp:HH:mm:ss}] [{li.Severity}] {li.Message}";
        if (!string.IsNullOrWhiteSpace(li.StackTrace))
            txt += Environment.NewLine + li.StackTrace!.TrimEnd();
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
            await cb.SetTextAsync(txt);
    }
}
