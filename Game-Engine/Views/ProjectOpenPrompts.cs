#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Media;
using Game_Engine.Core;

namespace Game_Engine.Views;

/// <summary>
/// Prompts shown when a project opens (trust / Restricted Mode, crash recovery, engine version)
/// and the non-blocking notification toast used by the global exception handlers.
/// </summary>
public static class ProjectOpenPrompts
{
    static WindowNotificationManager? s_notifications;
    static TopLevel? s_notificationHost;

    /// <summary>
    /// Ask whether to trust the opened project (unless already trusted) and set <see cref="ProjectTrust.IsRestricted"/>.
    /// Returns false when the project runs in Restricted Mode.
    /// </summary>
    public static async Task<bool> EnsureTrustDecisionAsync(Window owner)
    {
        var proj = ProjectService.Current;
        if (proj == null) { ProjectTrust.SetRestricted(false); return true; }
        if (ProjectTrust.IsTrusted(proj)) { ProjectTrust.SetRestricted(false); return true; }

        var choice = await ChooseAsync(owner, "Trust this project?",
            $"\"{proj.Name}\" has not been opened on this computer before.\n\n" +
            "Projects contain C# scripts and editor extensions that run with your user's permissions when compiled. " +
            "Only trust projects from sources you trust.\n\n" +
            "Restricted Mode opens the project without compiling or running any of its code. " +
            "Scripted components show as \"Missing script\" placeholders; their data is kept unchanged.",
            "Trust", "Open in Restricted Mode");

        if (choice == 0)
        {
            ProjectTrust.Trust(proj);
            ProjectTrust.SetRestricted(false);
            return true;
        }
        ProjectTrust.SetRestricted(true);
        Log.Warning($"[Trust] '{proj.Name}' opened in Restricted Mode: project scripts and editor extensions are not compiled.");
        return false;
    }

    /// <summary>Offer to restore recovery copies newer than their scenes (written by autosave or a crash).</summary>
    public static async Task OfferSceneRecoveryAsync(Window owner)
    {
        var pending = SceneRecovery.FindPending();
        if (pending.Count == 0) return;
        var entry = pending[0];
        string sceneName = string.IsNullOrEmpty(entry.ScenePath) ? "an untitled scene" : $"\"{System.IO.Path.GetFileName(entry.ScenePath)}\"";
        string reason = string.IsNullOrWhiteSpace(entry.Reason) ? "" : $" ({entry.Reason})";
        var choice = await ChooseAsync(owner, "Recover unsaved changes?",
            $"A recovery copy of {sceneName} from {entry.SavedUtc.ToLocalTime():g}{reason} is newer than the saved scene.\n\n" +
            "Restore opens the recovered scene (save it to keep the changes). Discard deletes the recovery copy.",
            "Restore", "Discard", "Later");
        try
        {
            if (choice == 0)
            {
                SceneRecovery.Restore(entry);
                if (!string.IsNullOrEmpty(entry.ScenePath))
                    ProjectService.RememberLastOpenedScene(entry.ScenePath);
            }
            else if (choice == 1)
            {
                foreach (var e in pending) SceneRecovery.Discard(e);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Recovery] Restoring the recovery copy failed");
            Notify("Recovery failed", ex.Message, NotificationType.Error);
        }
    }

    /// <summary>Non-blocking toast in the main window; falls back to the log when no window exists yet.</summary>
    public static void Notify(string title, string message, NotificationType type = NotificationType.Error)
    {
        void Show()
        {
            try
            {
                var host = (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                if (host == null) return;
                if (s_notifications == null || !ReferenceEquals(s_notificationHost, host))
                {
                    s_notificationHost = host;
                    s_notifications = new WindowNotificationManager(host)
                    {
                        Position = NotificationPosition.BottomRight,
                        MaxItems = 4
                    };
                }
                s_notifications.Show(new Notification(title, Truncate(message, 400), type, TimeSpan.FromSeconds(8)));
            }
            catch { }
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Show();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Show);
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>Modal chooser; returns the index of the clicked button (the last one when closed).</summary>
    public static async Task<int> ChooseAsync(Window owner, string title, string message, params string[] buttons)
    {
        int result = buttons.Length - 1;
        var dlg = new Window
        {
            Width = 520,
            SizeToContent = SizeToContent.Height,
            Title = title,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            var b = new Button { Content = buttons[i], MinWidth = 90 };
            b.Click += (_, __) => { result = index; dlg.Close(); };
            bar.Children.Add(b);
        }
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                bar
            }
        };
        await dlg.ShowDialog(owner);
        return result;
    }
}
