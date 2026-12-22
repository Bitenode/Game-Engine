using System;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace Game_Engine.Docking;

public sealed class ToolWindow : Window
{
    private readonly Action _onUserClose;
    private bool _suppress;
    private bool _closeApproved;

    /// <summary>Asked before a user close; returning false keeps the window open.</summary>
    public Func<Task<bool>>? CanUserClose { get; set; }

    public ToolWindow(string title, Control content, Action onUserClose)
    {
        Title = title;
        Content = content;
        _onUserClose = onUserClose;
        Width = 600; Height = 400;

        Closing += async (_, e) =>
        {
            if (_suppress || _closeApproved || CanUserClose == null) return;
            // The main window already asked about every panel before shutting down.
            if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown
                or WindowCloseReason.OwnerWindowClosing)
                return;
            e.Cancel = true;
            if (!await CanUserClose()) return;
            _closeApproved = true;
            Close();
        };

        Closed += (_, __) =>
        {
            // If user clicked X, tell manager to REMOVE the panel.
            // (When docking programmatically we call CloseFromManager() which sets _suppress.)
            if (!_suppress)
                _onUserClose();
        };
    }

    /// <summary>Close without invoking user-close callback.</summary>
    public void CloseFromManager()
    {
        _suppress = true;
        Close();
    }
}
