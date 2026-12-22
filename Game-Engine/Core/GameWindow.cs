#nullable enable
using Avalonia.Controls;
using Avalonia.Threading;

namespace Game_Engine.Core;

/// <summary>
/// Fullscreen control for game scripts. In a built player it drives the game window; in the editor it only
/// stores the value, so Play mode never resizes or un-maximizes the editor.
/// </summary>
public static class GameWindow
{
    private static Window? s_window;
    private static bool s_fullscreen;
    private static double s_windowedWidth = 1280, s_windowedHeight = 720;

    /// <summary>True when the build was set to start fullscreen (Build Settings). Use it as a settings default.</summary>
    public static bool StartedFullscreen { get; private set; }

    /// <summary>Borderless fullscreen on the window's display when true; a normal bordered window when false.</summary>
    public static bool Fullscreen
    {
        get => s_fullscreen;
        set
        {
            s_fullscreen = value;
            if (s_window != null)
                Dispatcher.UIThread.Post(() => Apply(s_window, value));
        }
    }

    /// <summary>Called by the player once its window exists, with the build's display settings.</summary>
    public static void Attach(Window window, bool fullscreen, int width, int height)
    {
        s_window = window;
        s_windowedWidth = width > 0 ? width : 1280;
        s_windowedHeight = height > 0 ? height : 720;
        StartedFullscreen = fullscreen;
        s_fullscreen = fullscreen;
        Apply(window, fullscreen);
    }

    private static void Apply(Window w, bool fullscreen)
    {
        if (!fullscreen)
        {
            w.WindowState = WindowState.Normal;
            SetBorder(w, true);
            w.Width = s_windowedWidth;
            w.Height = s_windowedHeight;
            if ((w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary) is { } s)
            {
                var px = s.Scaling;
                w.Position = new Avalonia.PixelPoint(
                    s.WorkingArea.X + (int)((s.WorkingArea.Width - s_windowedWidth * px) / 2),
                    s.WorkingArea.Y + (int)((s.WorkingArea.Height - s_windowedHeight * px) / 2));
            }
            return;
        }

        // Changing decorations on an open Win32 window restores its windowed size, so the border goes first
        // and the result is checked once the window has settled.
        SetBorder(w, false);
        w.WindowState = WindowState.FullScreen;
        Dispatcher.UIThread.Post(() =>
        {
            if (!s_fullscreen || CoversScreen(w)) return;
            w.WindowState = WindowState.Normal;
            w.WindowState = WindowState.FullScreen;
            Dispatcher.UIThread.Post(() =>
            {
                if (!s_fullscreen || CoversScreen(w)) return;
                if ((w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary) is not { } screen) return;
                Log.Warning("[Player] Fullscreen did not cover the display; sizing a borderless window to it instead.");
                w.WindowState = WindowState.Normal;
                w.Position = screen.Bounds.Position;
                w.Width = screen.Bounds.Width / screen.Scaling;
                w.Height = screen.Bounds.Height / screen.Scaling;
            }, DispatcherPriority.Background);
        }, DispatcherPriority.Background);
    }

    private static void SetBorder(Window w, bool border)
    {
#if ANDROID
        w.SystemDecorations = border ? SystemDecorations.Full : SystemDecorations.None;
#else
        w.WindowDecorations = border ? WindowDecorations.Full : WindowDecorations.None;
#endif
    }

    private static bool CoversScreen(Window w)
    {
        var screen = w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary;
        if (screen == null) return true;
        var scale = w.RenderScaling;
        return w.ClientSize.Width * scale >= screen.Bounds.Width - 2
            && w.ClientSize.Height * scale >= screen.Bounds.Height - 2;
    }
}
