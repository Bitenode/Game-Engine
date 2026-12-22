#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia.Threading;
using Game_Engine.Core;
using Game_Engine.Core.Editor;

namespace Game_Engine.Views;

/// <summary>
/// Editor-wide log history shared by every Console tab, so a tab that is hidden or opened later
/// still shows earlier messages and closed tabs do not stay subscribed to <see cref="Log.Logged"/>.
/// </summary>
public static class ConsoleLogStore
{
    public const int MaxRetained = 2000;
    const int TrimBatch = 250;

    static readonly List<LogItem> s_items = new();
    static readonly int[] s_counts = new int[Enum.GetValues<LogSeverity>().Length];
    static bool s_hooked;

    public static IReadOnlyList<LogItem> Items => s_items;

    /// <summary>Raised on the UI thread for every new item.</summary>
    public static event Action<LogItem>? Appended;
    /// <summary>Raised on the UI thread when items were cleared or trimmed from the front.</summary>
    public static event Action? Reset;

    /// <summary>Called with the error item while Play is running and Error Pause is on.</summary>
    public static Action<LogItem>? ErrorPauseHandler { get; set; }

    public static void EnsureHooked()
    {
        if (s_hooked) return;
        s_hooked = true;
        Log.Logged += OnLogged;
    }

    public static int Count(LogSeverity severity) => s_counts[(int)severity];

    public static void Clear()
    {
        s_items.Clear();
        Array.Clear(s_counts);
        Reset?.Invoke();
    }

    static void OnLogged(object? sender, LogItem item)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(() => Append(item), DispatcherPriority.Background);
        else
            Append(item);
    }

    internal static void Append(LogItem item)
    {
        bool trimmed = false;
        if (s_items.Count >= MaxRetained)
        {
            int n = Math.Min(TrimBatch, s_items.Count);
            for (int i = 0; i < n; i++) s_counts[(int)s_items[i].Severity]--;
            s_items.RemoveRange(0, n);
            trimmed = true;
        }
        s_items.Add(item);
        s_counts[(int)item.Severity]++;

        if (trimmed) Reset?.Invoke();
        else Appended?.Invoke(item);

        if (item.Severity == LogSeverity.Error && EditorSettings.ConsoleErrorPause && GameView.IsAnyViewPlaying)
            ErrorPauseHandler?.Invoke(item);
    }
}

/// <summary>One Console row; with Collapse on, identical messages share a row and bump <see cref="Count"/>.</summary>
public sealed class ConsoleRow : INotifyPropertyChanged
{
    int _count = 1;
    LogItem _item;

    public ConsoleRow(LogItem item) { _item = item; }

    public LogItem Item
    {
        get => _item;
        set
        {
            if (ReferenceEquals(_item, value)) return;
            _item = value;
            Raise(nameof(Item));
            Raise(nameof(Timestamp));
        }
    }

    public DateTime Timestamp => _item.Timestamp;
    public LogSeverity Severity => _item.Severity;
    public string Message => _item.Message;

    public int Count
    {
        get => _count;
        set
        {
            if (_count == value) return;
            _count = value;
            Raise(nameof(Count));
            Raise(nameof(CountText));
            Raise(nameof(HasCount));
        }
    }

    public string CountText => _count > 999 ? "999+" : _count.ToString();
    public bool HasCount => _count > 1;

    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static (LogSeverity, string) CollapseKey(LogItem item) => (item.Severity, item.Message ?? "");
}
