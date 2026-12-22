#nullable enable
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Game_Engine.Views;

public static class EditorDialogs
{
    /// <summary>Modal OK / Cancel question. False when cancelled, closed, or there is no owner window.</summary>
    public static async Task<bool> ConfirmAsync(Window? owner, string title, string message, string okText = "OK")
    {
        if (owner is null) return false;
        var tcs = new TaskCompletionSource<bool>();
        var yes = new Button { Content = okText, MinWidth = 80, IsDefault = true };
        var no = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { no, yes }
        });
        var win = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            Content = panel,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        yes.Click += (_, __) => { tcs.TrySetResult(true); win.Close(); };
        no.Click += (_, __) => { tcs.TrySetResult(false); win.Close(); };
        win.Closed += (_, __) => tcs.TrySetResult(false);
        await win.ShowDialog(owner);
        return await tcs.Task;
    }
}
