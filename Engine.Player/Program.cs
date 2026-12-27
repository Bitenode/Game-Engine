using Avalonia;
using System;
using System.IO;
using System.Runtime.InteropServices;
using Game_Engine.Core;
using Game_Engine.Core.Networking;
using Game_Engine.Core.Rendering.GPU;

namespace Game_Engine;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        string? buildJson = FindBuildJson(args);
        TryApplyGameIdentity(buildJson);

        // Logs live in writable per-game user data (%LOCALAPPDATA%\<Company>\<Product>\Logs), not the install dir.
        try
        {
            FileLogger.Start(GameIdentity.LogsDirectory, "player");
        }
        catch { }

        var smoke = PlayerSmokeRunner.TryParseArgs(args);
        if (smoke != null)
        {
            TryAttachConsole();
            if (string.IsNullOrEmpty(smoke.BuildJsonPath) && buildJson != null)
                smoke.BuildJsonPath = buildJson;
            var result = PlayerSmokeRunner.Run(smoke);
            FileLogger.Shutdown();
            Environment.Exit(result.ExitCode);
            return;
        }

        var dedicated = DedicatedServerHost.TryParseArgs(args);
        if (dedicated != null)
        {
            TryAllocConsole();
            Environment.ExitCode = DedicatedServerHost.Run(dedicated);
            return;
        }

        bool showFps = false;
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--fps", StringComparison.OrdinalIgnoreCase))
                showFps = true;
        }

#if NATIVE_WINDOW_HOST
        var native = Game_Engine.NativeHost.NativeWindowOptions.Parse(args, Environment.GetEnvironmentVariable);
        if (native.Enabled)
        {
            Environment.ExitCode = Game_Engine.NativeHost.GlfwPlayerHost.Run(native, buildJson, showFps);
            FileLogger.Shutdown();
            return;
        }
#endif

        if (buildJson == null)
        {
            const string msg = "Could not find Data/build.json. Place it next to the executable or pass its path as an argument.";
            Log.Error("[Player] " + msg);
            FileLogger.Flush();
            Console.Error.WriteLine(msg);
            ShowStartupError(msg);
            Environment.Exit(1);
            return;
        }

        App.BuildJsonPath = buildJson;
        App.ShowFpsHud = showFps;

        if (string.IsNullOrEmpty(ShaderProgram.BinaryCacheDirectory))
            ShaderProgram.BinaryCacheDirectory = Path.Combine(GameIdentity.LocalDataRoot, "ShaderCache");

        // Model and material loaders for scene files. Shared with the Xbox host.
        PlayerBootstrap.WireSceneSerialization();
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            FileLogger.WriteFatal("[Player] Window / graphics startup failed", ex);
            ShowStartupError("The game could not start:\n" + ex.Message +
                             (FileLogger.CurrentLogFilePath is { } log ? "\n\nLog: " + log : ""));
            Environment.Exit(1);
        }
    }

    static string? FindBuildJson(string[] args)
    {
        foreach (var arg in args)
        {
            if (!arg.StartsWith("-", StringComparison.Ordinal) && File.Exists(arg))
                return Path.GetFullPath(arg);
        }
        var candidate = Path.Combine(AppContext.BaseDirectory, "Data", "build.json");
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>Company/product decide the per-game data folder, so read them before anything writes there.</summary>
    static void TryApplyGameIdentity(string? buildJson)
    {
        if (buildJson == null) return;
        try
        {
            var cfg = PlayerBootstrap.ReadConfig(buildJson);
            GameIdentity.Set(cfg.CompanyName, cfg.ProductName);
        }
        catch { }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
                     .UsePlatformDetect()
                     .WithInterFont()
                     .LogToTrace();

    /// <summary>A WinExe has no console window; a message box is the only way a startup failure is seen.</summary>
    static void ShowStartupError(string message)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { MessageBoxW(IntPtr.Zero, message, GameIdentity.Product, 0x10 /* MB_ICONERROR */); } catch { }
    }

    /// <summary>WinExe hosts often have no console; allocate one for dedicated-server stdin commands.</summary>
    static void TryAllocConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { AllocConsole(); } catch { }
    }

    /// <summary>Smoke runs are started from a terminal / CI: write to the parent console when there is one.</summary>
    static void TryAttachConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (!Console.IsOutputRedirected && AttachConsole(-1))
            {
                var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                Console.SetOut(stdout);
            }
        }
        catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AttachConsole(int dwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
