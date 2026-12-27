#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Input;
using Game_Engine.Core.Networking;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.GLFW;
using Silk.NET.OpenGL;
using EngineMouseButton = Game_Engine.Core.Input.MouseButton;
using GlfwMonitor = Silk.NET.GLFW.Monitor;

namespace Game_Engine.NativeHost;

/// <summary>
/// Prototype player host: a GLFW window with its own desktop GL 3.3 core context and swap chain (WGL on Windows),
/// instead of Avalonia's <c>OpenGlControlBase</c>. Drives the shared <see cref="PlayerSimulation"/> and
/// <see cref="PlayerFrameRenderer"/> the same way the Xbox UWP host does. Opt-in; see <see cref="NativeWindowOptions"/>.
/// </summary>
public static unsafe class GlfwPlayerHost
{
    const int GlfwKeyEnter = 257, GlfwKeyF3 = 292;
    const int WarmupFrames = 60;

    static Glfw _glfw = null!;
    static WindowHandle* _win;
    static GlfwMonitor* _monitor;
    static NativeFullscreenMode _mode, _fullscreenMode;
    static int _windowedX, _windowedY, _windowedW = 1280, _windowedH = 720;
    static int _fbW = 1, _fbH = 1, _winW = 1, _winH = 1;
    static float _contentScale = 1f;
    static int _refreshHz = 60;
    static int _swapInterval = 1;
    static bool _tearControl;
    static NativeVSyncMode _vsyncMode;
    static volatile bool _swapDirty;
    static bool _toggleFullscreen;
    static bool _showStats;
    static bool _focused = true, _cursorInside;
    static bool _hasLastCursor;
    static double _lastCursorX, _lastCursorY;
    static int _buttonsHeld;

    // Window events arrive inside PollEvents, before the frame's Input.NewFrame. They wait here until
    // PlayerSimulation pumps them, or NewFrame would wipe the pressed/released edges.
    static readonly Queue<Action> s_input = new();

    // GLFW keeps raw function pointers: the delegates must outlive the window.
    static GlfwCallbacks.ErrorCallback? s_errorCb;
    static GlfwCallbacks.KeyCallback? s_keyCb;
    static GlfwCallbacks.MouseButtonCallback? s_mouseCb;
    static GlfwCallbacks.CursorPosCallback? s_cursorCb;
    static GlfwCallbacks.ScrollCallback? s_scrollCb;
    static GlfwCallbacks.WindowFocusCallback? s_focusCb;
    static GlfwCallbacks.CursorEnterCallback? s_enterCb;

    /// <returns>Process exit code.</returns>
    public static int Run(NativeWindowOptions opts, string? buildJson, bool showFps)
    {
        _showStats = showFps;
        _vsyncMode = opts.VSync;
        int owner = Environment.CurrentManagedThreadId;
        EngineDispatcher.UseQueue(() => Environment.CurrentManagedThreadId == owner);
        if (string.IsNullOrEmpty(ShaderProgram.BinaryCacheDirectory))
            ShaderProgram.BinaryCacheDirectory = Path.Combine(GameIdentity.LocalDataRoot, "ShaderCache");
        PlayerBootstrap.WireSceneSerialization();

        bool runGame = !opts.TestPattern && !string.IsNullOrEmpty(buildJson);
        PlayerBootstrap.BuildConfig? cfg = null;
        if (runGame)
        {
            try { cfg = PlayerBootstrap.ReadConfig(buildJson!); }
            catch (Exception ex)
            {
                Log.Error(ex, "[NativeHost] build.json could not be read; showing the test pattern");
                runGame = false;
            }
        }
        string title = cfg?.ProductName ?? "Engine.Player (native window test pattern)";
        _windowedW = cfg?.Width > 0 ? cfg.Width : 1280;
        _windowedH = cfg?.Height > 0 ? cfg.Height : 720;
        _mode = NativeWindowOptions.Resolve(opts.Fullscreen, cfg?.Fullscreen ?? false);
        _fullscreenMode = _mode == NativeFullscreenMode.Windowed ? NativeFullscreenMode.Borderless : _mode;

        _glfw = Glfw.GetApi();
        s_errorCb = (code, desc) => Log.Warning($"[NativeHost] GLFW {code}: {desc}");
        _glfw.SetErrorCallback(s_errorCb);
        if (!_glfw.Init())
        {
            Log.Error("[NativeHost] glfwInit failed");
            return 1;
        }

        GLContext? glCtx = null;
        PlayerFrameState? frame = null;
        PlayerSimulation? sim = null;
        bool timerPeriod = false;
        try
        {
            if (!CreateWindow(title))
                return 1;

            glCtx = new GLContext(name => _glfw.GetProcAddress(name));
            var gl = glCtx.GL;
            _tearControl = _glfw.ExtensionSupported("WGL_EXT_swap_control_tear")
                           || _glfw.ExtensionSupported("GLX_EXT_swap_control_tear");
            ApplySwapInterval();
            ProjectQualitySettings.Changed += () => _swapDirty = true;
            LogContext(gl, glCtx);

            // Something on screen while the scene loads and shaders compile.
            gl.ClearColor(0f, 0f, 0f, 1f);
            gl.Clear(ClearBufferMask.ColorBufferBit);
            _glfw.ShowWindow(_win);
            _glfw.SwapBuffers(_win);
            _glfw.PollEvents();

            bool sceneDirty = false;
            if (runGame)
            {
                var load = Stopwatch.StartNew();
                PlayerBootstrap.Load(buildJson!);
                EngineDispatcher.Drain();
                GameWindow.Fullscreen = _mode != NativeFullscreenMode.Windowed;

                var res = new ViewRenderResources();
                int shadowRes = ProjectQualitySettings.Current.EffectiveShadowResolution(Light.FindMainLight()?.ShadowResolution ?? 2048);
                res.Initialize(gl, glCtx.IsES, shadowResolution: shadowRes, csmResolution: shadowRes);
                frame = new PlayerFrameState { Res = res, Playing = true };
                frame.FpsTick.Restart();
                frame.FpsWindow.Restart();
                PlayerFrameRenderer.RebuildSceneCaches(frame);
                SceneService.Changed += () => sceneDirty = true;

                LoadingScreen.Show("Starting…", 1f);
                sim = new PlayerSimulation { PumpInput = PumpInput };
                sim.Start();
                Input.ClearAll();
                _swapDirty = true; // the build's quality settings were just installed
                Log.Info($"[NativeHost] Game loaded in {load.ElapsedMilliseconds} ms (scene '{cfg!.StartupScene}', {SceneService.Root.Count} root objects)");
            }

            if (_swapDirty) ApplySwapInterval();
            timerPeriod = timeBeginPeriod(1) == 0;

            var clock = Stopwatch.StartNew();
            var window = new FramePacingStats(1200);
            var overall = new FramePacingStats(20000);
            long lastPresent = 0, nextCapDeadline = 0, lastReport = 0, lastTitle = 0;
            long frameIndex = 0;
            int consecutiveErrors = 0;
            string? lastScene = SceneService.CurrentScenePath;
            bool lastScriptFullscreen = GameWindow.Fullscreen;

            while (!_glfw.WindowShouldClose(_win))
            {
                _glfw.PollEvents();
                EngineDispatcher.Drain();

                if (GameWindow.Fullscreen != lastScriptFullscreen)
                {
                    lastScriptFullscreen = GameWindow.Fullscreen;
                    SetMode(lastScriptFullscreen ? _fullscreenMode : NativeFullscreenMode.Windowed);
                }
                if (_toggleFullscreen)
                {
                    _toggleFullscreen = false;
                    SetMode(_mode == NativeFullscreenMode.Windowed ? _fullscreenMode : NativeFullscreenMode.Windowed);
                    lastScriptFullscreen = _mode != NativeFullscreenMode.Windowed;
                    GameWindow.Fullscreen = lastScriptFullscreen;
                }
                if (_swapDirty) ApplySwapInterval();

                _glfw.GetFramebufferSize(_win, out _fbW, out _fbH);
                _glfw.GetWindowSize(_win, out _winW, out _winH);
                if (_fbW <= 0 || _fbH <= 0)
                {
                    // Minimized: keep the simulation alive but do not spin.
                    _glfw.WaitEventsTimeout(0.05);
                    lastPresent = 0;
                    continue;
                }

                try
                {
                    if (frame != null && sim != null)
                    {
                        sim.TickUpdate(_fbW, _fbH, _focused && (_cursorInside || _buttonsHeld != 0));
                        var sceneNow = SceneService.CurrentScenePath;
                        if (sceneDirty || !string.Equals(sceneNow, lastScene, StringComparison.OrdinalIgnoreCase))
                        {
                            sceneDirty = false;
                            lastScene = sceneNow;
                            PlayerFrameRenderer.RebuildSceneCaches(frame);
                        }
                        MaterialRebind.RepairScene();
                        frame.Playing = true;
                        frame.RenderScale = 1;
                        frame.WidthDip = _fbW;
                        frame.HeightDip = _fbH;
                        PlayerFrameRenderer.Render(gl, frame, 0);
                    }
                    else
                    {
                        RenderTestPattern(gl, clock.Elapsed.TotalSeconds, frameIndex);
                    }
                    consecutiveErrors = 0;
                }
                catch (Exception ex)
                {
                    consecutiveErrors++;
                    Log.Error(ex, $"[NativeHost] Frame {frameIndex} failed ({consecutiveErrors}/10)");
                    if (consecutiveErrors >= 10) throw;
                }

                _glfw.SwapBuffers(_win);
                if (opts.GlFinish) gl.Finish();

                long now = clock.ElapsedTicks;
                if (lastPresent != 0)
                {
                    double ms = (now - lastPresent) * 1000.0 / Stopwatch.Frequency;
                    window.Add(ms);
                    if (frameIndex > WarmupFrames) overall.Add(ms);
                }
                lastPresent = now;
                frameIndex++;

                double targetMs = TargetFrameMs();
                if (opts.ReportIntervalSeconds > 0 && now - lastReport >= (long)(opts.ReportIntervalSeconds * Stopwatch.Frequency))
                {
                    lastReport = now;
                    Log.Info($"[NativeHost] Pacing ({DescribeSwap()}, {_fbW}x{_fbH}, {_mode}): {window.Snapshot(targetMs)}");
                    window.Clear();
                }
                if (_mode == NativeFullscreenMode.Windowed && now - lastTitle >= Stopwatch.Frequency / 2)
                {
                    lastTitle = now;
                    if (_showStats)
                    {
                        var snap = window.Snapshot(targetMs);
                        _glfw.SetWindowTitle(_win, $"{title}  |  {snap.Fps:F0} fps  {snap.MeanMs:F2} ms (p99 {snap.P99Ms:F2})  |  native GL, {DescribeSwap()}");
                    }
                    else
                        _glfw.SetWindowTitle(_win, title);
                }

                if (opts.ExitAfterFrames > 0 && frameIndex >= opts.ExitAfterFrames)
                    _glfw.SetWindowShouldClose(_win, true);

                // Frame cap only when the swap chain is not pacing us.
                int cap = ProjectQualitySettings.Current.TargetFrameRate;
                if (_swapInterval == 0 && cap > 0)
                {
                    long period = Stopwatch.Frequency / cap;
                    nextCapDeadline = nextCapDeadline <= 0 || now - nextCapDeadline > period ? now + period : nextCapDeadline + period;
                    WaitUntil(clock, nextCapDeadline);
                }
                else
                    nextCapDeadline = 0;
            }

            Log.Info($"[NativeHost] Closed after {frameIndex} frames. Steady-state pacing (after {WarmupFrames} warm-up frames, {DescribeSwap()}): {overall.Snapshot(TargetFrameMs())}");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[NativeHost] Native window host failed");
            FileLogger.Flush();
            return 1;
        }
        finally
        {
            if (timerPeriod) timeEndPeriod(1);
            try { sim?.Stop(); } catch { }
            try { if (NetworkManager.IsActive) NetworkManager.Stop(); } catch { }
            if (glCtx != null)
            {
                try
                {
                    SceneRenderer.DisposeStaticGlResources(glCtx.GL);
                    CustomShaderCache.ClearContext(glCtx.GL);
                    frame?.DisposeGpu();
                }
                catch (Exception ex) { Log.Warning("[NativeHost] GPU teardown: " + ex.Message); }
                glCtx.Dispose();
            }
            if (_win != null) _glfw.DestroyWindow(_win);
            _win = null;
            _glfw.Terminate();
            FileLogger.Flush();
        }
    }

    static bool CreateWindow(string title)
    {
        _glfw.DefaultWindowHints();
        _glfw.WindowHint(WindowHintClientApi.ClientApi, ClientApi.OpenGL);
        _glfw.WindowHint(WindowHintInt.ContextVersionMajor, 3);
        _glfw.WindowHint(WindowHintInt.ContextVersionMinor, 3);
        _glfw.WindowHint(WindowHintOpenGlProfile.OpenGlProfile, OpenGlProfile.Core);
        _glfw.WindowHint(WindowHintBool.OpenGLForwardCompat, true);
        _glfw.WindowHint(WindowHintBool.DoubleBuffer, true);
        _glfw.WindowHint(WindowHintInt.DepthBits, 24);
        _glfw.WindowHint(WindowHintInt.StencilBits, 8);
        _glfw.WindowHint(WindowHintBool.Visible, false);
        _glfw.WindowHint(WindowHintBool.Decorated, _mode == NativeFullscreenMode.Windowed);

        _monitor = _glfw.GetPrimaryMonitor();
        var vm = _monitor != null ? _glfw.GetVideoMode(_monitor) : null;
        int mw = vm != null ? vm->Width : _windowedW, mh = vm != null ? vm->Height : _windowedH;
        int mx = 0, my = 0;
        if (_monitor != null) _glfw.GetMonitorPos(_monitor, out mx, out my);
        _windowedW = Math.Min(_windowedW, mw);
        _windowedH = Math.Min(_windowedH, mh);
        _windowedX = mx + (mw - _windowedW) / 2;
        _windowedY = my + (mh - _windowedH) / 2;

        if (_mode == NativeFullscreenMode.Exclusive && _monitor != null && vm != null)
        {
            _glfw.WindowHint(WindowHintInt.RefreshRate, vm->RefreshRate);
            _win = _glfw.CreateWindow(mw, mh, title, _monitor, null);
        }
        else if (_mode == NativeFullscreenMode.Borderless)
        {
            _win = _glfw.CreateWindow(mw, mh, title, null, null);
            if (_win != null) _glfw.SetWindowPos(_win, mx, my);
        }
        else
        {
            _win = _glfw.CreateWindow(_windowedW, _windowedH, title, null, null);
            if (_win != null) _glfw.SetWindowPos(_win, _windowedX, _windowedY);
        }

        if (_win == null)
        {
            Log.Error("[NativeHost] Could not create a GLFW window with an OpenGL 3.3 core context");
            return false;
        }

        _glfw.MakeContextCurrent(_win);
        RefreshMonitorInfo();
        HookInput();
        return true;
    }

    static void SetMode(NativeFullscreenMode mode)
    {
        if (mode == _mode || _win == null) return;
        if (_mode == NativeFullscreenMode.Windowed)
        {
            _glfw.GetWindowPos(_win, out _windowedX, out _windowedY);
            _glfw.GetWindowSize(_win, out _windowedW, out _windowedH);
        }
        var monitor = _monitor != null ? _monitor : _glfw.GetPrimaryMonitor();
        var vm = monitor != null ? _glfw.GetVideoMode(monitor) : null;
        int mx = 0, my = 0;
        if (monitor != null) _glfw.GetMonitorPos(monitor, out mx, out my);

        switch (mode)
        {
            case NativeFullscreenMode.Exclusive when monitor != null && vm != null:
                _glfw.SetWindowMonitor(_win, monitor, 0, 0, vm->Width, vm->Height, vm->RefreshRate);
                break;
            case NativeFullscreenMode.Borderless when vm != null:
                if (_mode == NativeFullscreenMode.Exclusive)
                    _glfw.SetWindowMonitor(_win, null, mx, my, vm->Width, vm->Height, 0);
                _glfw.SetWindowAttrib(_win, WindowAttributeSetter.Decorated, false);
                _glfw.SetWindowMonitor(_win, null, mx, my, vm->Width, vm->Height, 0);
                break;
            default:
                mode = NativeFullscreenMode.Windowed;
                _glfw.SetWindowMonitor(_win, null, _windowedX, _windowedY, _windowedW, _windowedH, 0);
                _glfw.SetWindowAttrib(_win, WindowAttributeSetter.Decorated, true);
                break;
        }
        _mode = mode;
        if (mode != NativeFullscreenMode.Windowed) _fullscreenMode = mode;
        RefreshMonitorInfo();
        // Some drivers reset the swap interval when the window changes monitor or mode.
        _swapDirty = true;
        _hasLastCursor = false;
        Log.Info($"[NativeHost] Window mode -> {mode} ({_refreshHz} Hz)");
    }

    /// <summary>Monitor under the window centre, its refresh rate and DPI scale.</summary>
    static void RefreshMonitorInfo()
    {
        GlfwMonitor* best = _glfw.GetWindowMonitor(_win);
        if (best == null)
        {
            _glfw.GetWindowPos(_win, out int wx, out int wy);
            _glfw.GetWindowSize(_win, out int ww, out int wh);
            int cx = wx + ww / 2, cy = wy + wh / 2;
            var monitors = _glfw.GetMonitors(out int count);
            for (int i = 0; i < count && monitors != null; i++)
            {
                var vm = _glfw.GetVideoMode(monitors[i]);
                if (vm == null) continue;
                _glfw.GetMonitorPos(monitors[i], out int mx, out int my);
                if (cx >= mx && cx < mx + vm->Width && cy >= my && cy < my + vm->Height) { best = monitors[i]; break; }
            }
        }
        if (best == null) best = _glfw.GetPrimaryMonitor();
        if (best == null) return;
        _monitor = best;
        var mode = _glfw.GetVideoMode(best);
        if (mode != null && mode->RefreshRate > 0) _refreshHz = mode->RefreshRate;
        _glfw.GetMonitorContentScale(best, out float sx, out _);
        _contentScale = sx > 0.01f ? sx : 1f;
    }

    static void ApplySwapInterval()
    {
        _swapDirty = false;
        _swapInterval = NativeWindowOptions.SwapIntervalFor(_vsyncMode, ProjectQualitySettings.Current.VSync, _tearControl);
        _glfw.SwapInterval(_swapInterval);
    }

    static double TargetFrameMs()
    {
        if (_swapInterval != 0) return 1000.0 / Math.Max(1, _refreshHz);
        int cap = ProjectQualitySettings.Current.TargetFrameRate;
        return cap > 0 ? 1000.0 / cap : 0;
    }

    static string DescribeSwap()
        => _swapInterval switch
        {
            0 => ProjectQualitySettings.Current.TargetFrameRate > 0 ? $"vsync off, cap {ProjectQualitySettings.Current.TargetFrameRate} fps" : "vsync off",
            -1 => $"adaptive vsync @ {_refreshHz} Hz",
            _ => $"vsync @ {_refreshHz} Hz",
        };

    static void LogContext(GL gl, GLContext ctx)
    {
        string renderer = gl.GetStringS(StringName.Renderer) ?? "?";
        string vendor = gl.GetStringS(StringName.Vendor) ?? "?";
        string glsl = gl.GetStringS(StringName.ShadingLanguageVersion) ?? "?";
        _glfw.GetFramebufferSize(_win, out int fw, out int fh);
        Log.Info($"[NativeHost] GLFW window: GL_VERSION='{ctx.VersionString}' GL_RENDERER='{renderer}' GL_VENDOR='{vendor}' GLSL='{glsl}' ES={ctx.IsES}");
        Log.Info($"[NativeHost] Swap chain: {DescribeSwap()} (interval {_swapInterval}, tear control {(_tearControl ? "yes" : "no")}), monitor {_refreshHz} Hz, scale {_contentScale:F2}, framebuffer {fw}x{fh}, mode {_mode}");
    }

    static void RenderTestPattern(GL gl, double seconds, long frameIndex)
    {
        int w = _fbW, h = _fbH;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        gl.Viewport(0, 0, (uint)w, (uint)h);
        gl.Disable(EnableCap.ScissorTest);
        gl.ClearColor(0.06f, 0.06f, 0.09f, 1f);
        gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        gl.Enable(EnableCap.ScissorTest);

        // Static colour bars across the top quarter.
        ReadOnlySpan<float> bars = stackalloc float[] { 1, 1, 1, 1, 1, 0, 0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 0, 1, 0, 0, 1, 0, 0, 0 };
        int barW = Math.Max(1, w / 8);
        for (int i = 0; i < 8; i++)
        {
            gl.Scissor(i * barW, h - h / 4, (uint)barW, (uint)(h / 4));
            gl.ClearColor(bars[i * 3], bars[i * 3 + 1], bars[i * 3 + 2], 1f);
            gl.Clear(ClearBufferMask.ColorBufferBit);
        }

        // A bar moving at constant speed (one screen width every 2 s): judder and tearing show up as jumps/splits.
        int moveW = Math.Max(4, w / 40);
        int x = (int)((seconds * 0.5 % 1.0) * (w + moveW)) - moveW;
        gl.Scissor(Math.Max(0, x), 0, (uint)moveW, (uint)(h - h / 4));
        gl.ClearColor(1f, 1f, 1f, 1f);
        gl.Clear(ClearBufferMask.ColorBufferBit);

        // Frame-parity square: alternates every presented frame (a duplicated/dropped frame breaks the flicker).
        int sq = Math.Max(16, h / 20);
        gl.Scissor(0, 0, (uint)sq, (uint)sq);
        float p = (frameIndex & 1) == 0 ? 1f : 0f;
        gl.ClearColor(p, p, p, 1f);
        gl.Clear(ClearBufferMask.ColorBufferBit);

        gl.Disable(EnableCap.ScissorTest);
    }

    static void HookInput()
    {
        s_keyCb = (_, key, _, action, mods) =>
        {
            int k = (int)key;
            if (action == InputAction.Press && k == GlfwKeyEnter && (mods & KeyModifiers.Alt) != 0)
            {
                _toggleFullscreen = true;
                return;
            }
            if (k == GlfwKeyF3)
            {
                if (action == InputAction.Press) _showStats = !_showStats;
                return;
            }
            var code = GlfwKeyMap.FromGlfw(k);
            if (code == KeyCode.None) return;
            bool shift = (mods & KeyModifiers.Shift) != 0, ctrl = (mods & KeyModifiers.Control) != 0;
            if (action == InputAction.Release)
                s_input.Enqueue(() => Input.FeedKeyUp(code));
            else
                s_input.Enqueue(() =>
                {
                    Input.FeedKeyDown(code);
                    if (Game_Engine.Core.Component.UI.UIInputField.AnyFocused)
                        Input.PushFieldEdit(code, shift, ctrl);
                });
        };
        s_mouseCb = (_, button, action, _) =>
        {
            EngineMouseButton b;
            switch ((int)button)
            {
                case 0: b = EngineMouseButton.Left; break;
                case 1: b = EngineMouseButton.Right; break;
                case 2: b = EngineMouseButton.Middle; break;
                default: return;
            }
            if (action == InputAction.Press)
            {
                _buttonsHeld |= 1 << (int)b;
                s_input.Enqueue(() => { Input.FeedMouseButtonDown(b); Input.PlayViewportCaptureActive = true; });
            }
            else if (action == InputAction.Release)
            {
                _buttonsHeld &= ~(1 << (int)b);
                bool released = _buttonsHeld == 0;
                s_input.Enqueue(() =>
                {
                    Input.FeedMouseButtonUp(b);
                    if (released) Input.PlayViewportCaptureActive = false;
                });
            }
        };
        s_cursorCb = (_, x, y) =>
        {
            // Window coordinates to framebuffer pixels (the engine UI works in swap chain pixels).
            float sx = _winW > 0 ? (float)_fbW / _winW : 1f;
            float sy = _winH > 0 ? (float)_fbH / _winH : 1f;
            float px = (float)x * sx, py = (float)y * sy;
            // Look deltas in DIPs, matching the Avalonia player's sensitivity.
            float dx = _hasLastCursor ? (float)(x - _lastCursorX) / _contentScale : 0f;
            float dy = _hasLastCursor ? (float)(y - _lastCursorY) / _contentScale : 0f;
            _lastCursorX = x; _lastCursorY = y; _hasLastCursor = true;
            s_input.Enqueue(() =>
            {
                Input.FeedMousePosition(px, py);
                if (dx != 0f || dy != 0f) Input.FeedMouseDelta(dx, dy);
            });
        };
        s_scrollCb = (_, _, dy) => s_input.Enqueue(() => Input.FeedMouseScroll((float)dy));
        s_focusCb = (_, focused) =>
        {
            _focused = focused;
            if (focused) return;
            _hasLastCursor = false;
            _buttonsHeld = 0;
            // Key-up events are not delivered to an unfocused window. Drop held keys so nothing sticks.
            s_input.Enqueue(() =>
            {
                bool worldInput = Input.WorldInputEnabled;
                Input.ClearAll();
                Input.WorldInputEnabled = worldInput;
            });
        };
        s_enterCb = (_, entered) =>
        {
            _cursorInside = entered;
            if (!entered) _hasLastCursor = false;
        };

        _glfw.SetKeyCallback(_win, s_keyCb);
        _glfw.SetMouseButtonCallback(_win, s_mouseCb);
        _glfw.SetCursorPosCallback(_win, s_cursorCb);
        _glfw.SetScrollCallback(_win, s_scrollCb);
        _glfw.SetWindowFocusCallback(_win, s_focusCb);
        _glfw.SetCursorEnterCallback(_win, s_enterCb);
    }

    /// <summary>Runs on the game thread after Input.NewFrame (see <see cref="PlayerSimulation.PumpInput"/>).</summary>
    static void PumpInput()
    {
        while (s_input.TryDequeue(out var feed))
            feed();
    }

    static void WaitUntil(Stopwatch clock, long deadlineTicks)
    {
        while (true)
        {
            long remain = deadlineTicks - clock.ElapsedTicks;
            if (remain <= 0) return;
            if (remain * 1000.0 / Stopwatch.Frequency > 2.0) System.Threading.Thread.Sleep(1);
            else System.Threading.Thread.SpinWait(64);
        }
    }

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint uMilliseconds);
}
