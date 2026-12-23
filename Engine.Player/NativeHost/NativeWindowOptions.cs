#nullable enable
using System;

namespace Game_Engine.NativeHost;

public enum NativeVSyncMode
{
    /// <summary>Use <c>ProjectQualitySettings.VSync</c>.</summary>
    Project,
    Off,
    On,
    /// <summary>Swap interval -1 (late swaps tear instead of waiting a whole refresh) when the driver supports it.</summary>
    Adaptive,
}

public enum NativeFullscreenMode
{
    /// <summary>Use the build's <c>resolution.fullscreen</c> flag (borderless when true).</summary>
    Build,
    Windowed,
    /// <summary>Undecorated window covering the monitor at its current video mode (no mode switch).</summary>
    Borderless,
    /// <summary>Monitor-owned fullscreen window (GLFW). May switch the display mode and refresh rate.</summary>
    Exclusive,
}

/// <summary>
/// Opt-in switches for the GLFW native player window prototype. Off unless <c>--native-window</c> is passed or
/// <c>GAMEENGINE_NATIVE_WINDOW</c> is set to 1/true/yes/on. Parsed on every TFM; only the Windows desktop
/// target has a host that acts on it.
/// </summary>
public sealed class NativeWindowOptions
{
    public const string EnableArg = "--native-window";
    public const string EnableEnv = "GAMEENGINE_NATIVE_WINDOW";
    public const string VSyncEnv = "GAMEENGINE_NATIVE_VSYNC";
    public const string FullscreenEnv = "GAMEENGINE_NATIVE_FULLSCREEN";

    public bool Enabled { get; init; }
    public NativeVSyncMode VSync { get; init; } = NativeVSyncMode.Project;
    public NativeFullscreenMode Fullscreen { get; init; } = NativeFullscreenMode.Build;
    /// <summary>Skip the game and draw a moving test pattern (frame pacing / tearing check).</summary>
    public bool TestPattern { get; init; }
    /// <summary>Close after this many presented frames (0 = run until the window is closed).</summary>
    public int ExitAfterFrames { get; init; }
    /// <summary>glFinish after every swap so CPU frame times track the display instead of the driver queue.</summary>
    public bool GlFinish { get; init; }
    /// <summary>Pacing report interval in seconds (0 = only at exit).</summary>
    public double ReportIntervalSeconds { get; init; } = 5;

    /// <param name="args">Command line.</param>
    /// <param name="getEnv">Environment lookup (injectable for tests).</param>
    public static NativeWindowOptions Parse(string[] args, Func<string, string?> getEnv)
    {
        bool enabled = IsTruthy(getEnv(EnableEnv));
        var vsync = ParseVSync(getEnv(VSyncEnv)) ?? NativeVSyncMode.Project;
        var fullscreen = ParseFullscreen(getEnv(FullscreenEnv)) ?? NativeFullscreenMode.Build;
        bool testPattern = false, glFinish = false;
        int exitAfter = 0;
        double report = 5;

        foreach (var raw in args ?? Array.Empty<string>())
        {
            if (string.IsNullOrEmpty(raw) || !raw.StartsWith("--native-", StringComparison.OrdinalIgnoreCase))
                continue;
            int eq = raw.IndexOf('=');
            string name = (eq >= 0 ? raw[..eq] : raw).ToLowerInvariant();
            string? value = eq >= 0 ? raw[(eq + 1)..] : null;
            switch (name)
            {
                case EnableArg:
                    enabled = value == null || IsTruthy(value);
                    break;
                case "--native-vsync":
                    vsync = ParseVSync(value ?? "on") ?? vsync;
                    break;
                case "--native-fullscreen":
                    fullscreen = ParseFullscreen(value ?? "borderless") ?? fullscreen;
                    break;
                case "--native-test-pattern":
                    testPattern = value == null || IsTruthy(value);
                    break;
                case "--native-exit-after":
                    if (int.TryParse(value, out var n)) exitAfter = Math.Clamp(n, 0, 10_000_000);
                    break;
                case "--native-gl-finish":
                    glFinish = value == null || IsTruthy(value);
                    break;
                case "--native-report":
                    if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var s))
                        report = Math.Clamp(s, 0, 3600);
                    break;
            }
        }

        return new NativeWindowOptions
        {
            Enabled = enabled,
            VSync = vsync,
            Fullscreen = fullscreen,
            TestPattern = testPattern,
            ExitAfterFrames = exitAfter,
            GlFinish = glFinish,
            ReportIntervalSeconds = report,
        };
    }

    /// <summary>Swap interval for a mode: 0 off, 1 on, -1 adaptive (falls back to 1 without tear control).</summary>
    public static int SwapIntervalFor(NativeVSyncMode mode, bool projectVSync, bool tearControlSupported)
        => mode switch
        {
            NativeVSyncMode.Off => 0,
            NativeVSyncMode.On => 1,
            NativeVSyncMode.Adaptive => tearControlSupported ? -1 : 1,
            _ => projectVSync ? 1 : 0,
        };

    /// <summary>Resolve <see cref="NativeFullscreenMode.Build"/> against build.json's fullscreen flag.</summary>
    public static NativeFullscreenMode Resolve(NativeFullscreenMode mode, bool buildFullscreen)
        => mode != NativeFullscreenMode.Build ? mode
            : buildFullscreen ? NativeFullscreenMode.Borderless : NativeFullscreenMode.Windowed;

    static bool IsTruthy(string? v)
        => v != null && (v == "1"
            || v.Equals("true", StringComparison.OrdinalIgnoreCase)
            || v.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || v.Equals("on", StringComparison.OrdinalIgnoreCase));

    static NativeVSyncMode? ParseVSync(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        return v.Trim().ToLowerInvariant() switch
        {
            "0" or "off" or "false" or "no" => NativeVSyncMode.Off,
            "1" or "on" or "true" or "yes" => NativeVSyncMode.On,
            "-1" or "adaptive" => NativeVSyncMode.Adaptive,
            "project" => NativeVSyncMode.Project,
            _ => null,
        };
    }

    static NativeFullscreenMode? ParseFullscreen(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        return v.Trim().ToLowerInvariant() switch
        {
            "windowed" or "window" or "off" or "0" => NativeFullscreenMode.Windowed,
            "borderless" or "1" or "on" => NativeFullscreenMode.Borderless,
            "exclusive" => NativeFullscreenMode.Exclusive,
            "build" => NativeFullscreenMode.Build,
            _ => null,
        };
    }
}
