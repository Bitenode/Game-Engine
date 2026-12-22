using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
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

        RebuildVisibleLogs();
        Log.Info("Console ready. Type 'help' for commands. Double-click a line with a .cs path to open the editor.");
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
        var win = this.GetVisualRoot() as Window;
        if (ConsoleLogNavigation.TryOpenFromMessage(li.Message ?? "", win)
            || (li.StackTrace != null && ConsoleLogNavigation.TryOpenFromMessage(li.StackTrace, win)))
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
