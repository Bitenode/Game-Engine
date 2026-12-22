#nullable enable
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Game_Engine.Core;
using Game_Engine.Core.Networking;
using Game_Engine.Core.Rendering.GPU;
using System;
using System.IO;
using System.Threading.Tasks;

namespace Game_Engine;

public partial class PlayerRoot : UserControl
{
    public PlayerRoot()
    {
        if (string.IsNullOrEmpty(ShaderProgram.BinaryCacheDirectory))
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
            ShaderProgram.BinaryCacheDirectory = Path.Combine(baseDir, "GameEnginePlayer", "ShaderCache");
        }

        InitializeComponent();
        Loaded += OnLoaded;
        DetachedFromVisualTree += OnDetached;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnDetached(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Cleanup();
    }

    internal void Cleanup()
    {
        if (NetworkManager.IsActive)
            NetworkManager.Stop();
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        var view = this.FindControl<PlayerView>("View");
        if (view != null)
        {
            view.GlInitFailed += msg => Dispatcher.UIThread.Post(() =>
                ShowError("Graphics could not be initialized",
                    "OpenGL/DirectX setup failed: " + msg + "\nUpdate your graphics drivers and try again."));
        }

        try
        {
            await LoadBuildConfigAsync();
            DispatcherTimer.RunOnce(() =>
            {
                if (view != null && !view.GlReady && this.FindControl<Border>("ErrorPanel") is { IsVisible: false })
                {
                    Log.Error("[Player] No graphics context after startup (OpenGL/ANGLE unavailable).");
                    ShowError("Graphics could not be initialized",
                        "No OpenGL context was created. Update your graphics drivers and try again.");
                }
            }, TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Player] Fatal startup error");
            FileLogger.Flush();
            ShowError("The game could not start", ex.Message);
        }
    }

    /// <summary>Show a startup error over the game view (the log path is included for support).</summary>
    public void ShowError(string title, string message)
    {
        if (this.FindControl<Border>("ErrorPanel") is not { } panel) return;
        if (this.FindControl<TextBlock>("ErrorTitle") is { } t) t.Text = title;
        if (this.FindControl<TextBlock>("ErrorText") is { } m) m.Text = message;
        if (this.FindControl<TextBlock>("ErrorLogPath") is { } p)
            p.Text = FileLogger.CurrentLogFilePath is { } log ? "Log: " + log : "";
        panel.IsVisible = true;
        LoadingScreen.Hide();
    }

    private async Task LoadBuildConfigAsync()
    {
        var buildJsonPath = App.BuildJsonPath;
        if (string.IsNullOrEmpty(buildJsonPath) || !File.Exists(buildJsonPath))
            throw new FileNotFoundException("build.json not found.");

        var cfg = PlayerBootstrap.ReadConfig(buildJsonPath);

        var host = TopLevel.GetTopLevel(this) as Window;
        if (host != null)
        {
            host.Title = cfg.ProductName;
            GameWindow.Attach(host, cfg.Fullscreen, cfg.Width, cfg.Height);
            // Multi-GB Assets.dll extraction runs off the UI thread so the window stays responsive.
            host.Title = $"{cfg.ProductName} — preparing assets…";
        }

        var extractedRoot = await Task.Run(() =>
        {
            PlayerBootstrap.VerifyIntegrity(cfg);
            return PlayerBootstrap.ExtractAssetDll(cfg.DataDir, p => Dispatcher.UIThread.Post(() =>
            {
                if (host != null)
                    host.Title = $"{cfg.ProductName} — unpacking assets {(int)(p * 100)}%";
            }));
        }).ConfigureAwait(true);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (host != null)
                host.Title = cfg.ProductName;

            PlayerBootstrap.LoadPrepared(cfg, extractedRoot);
            LoadingScreen.Show("Starting…", 1f);

            var view = this.FindControl<PlayerView>("View");
            view?.StartPlaying();
        });
    }
}
