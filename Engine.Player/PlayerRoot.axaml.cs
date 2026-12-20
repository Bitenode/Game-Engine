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
        try
        {
            await LoadBuildConfigAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Player] Fatal startup error");
        }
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
            host.Width = cfg.Width;
            host.Height = cfg.Height;
            if (cfg.Fullscreen)
            {
                host.WindowState = WindowState.FullScreen;
#if ANDROID
                host.SystemDecorations = SystemDecorations.None;
#else
                host.WindowDecorations = WindowDecorations.None;
#endif
            }
            // Multi-GB Assets.dll extraction runs off the UI thread so the window stays responsive.
            host.Title = $"{cfg.ProductName} — preparing assets…";
        }

        var extractedRoot = await Task.Run(() => PlayerBootstrap.ExtractAssetDll(cfg.DataDir)).ConfigureAwait(true);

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
