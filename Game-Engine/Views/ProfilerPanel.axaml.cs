using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;
using Game_Engine.Core;

namespace Game_Engine.Views;

public partial class ProfilerPanel : UserControl
{
    private readonly DispatcherTimer _refreshTimer;

    public ProfilerPanel()
    {
        InitializeComponent();

        EnableToggle.IsCheckedChanged += (_, _) =>
        {
            Profiler.Enabled = EnableToggle.IsChecked == true;
        };
        ScriptSampleToggle.IsCheckedChanged += (_, _) =>
        {
            Profiler.SampleScripts = ScriptSampleToggle.IsChecked == true;
        };

        // Refresh the UI at ~10 Hz to avoid excessive overhead
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _refreshTimer.Tick += (_, _) => RefreshUI();
        _refreshTimer.Start();
    }

    private void RefreshUI()
    {
        RefreshScriptBreakdown();

        if (!Profiler.Enabled || Profiler.FrameCount == 0)
        {
            FpsLabel.Text = "FPS: --";
            FrameTimeLabel.Text = "Frame: -- ms";
            GcStatsLabel.Text = "Alloc: -- KB/f | Heap: -- MB | GC: --/--/--";
            RenderPassesLabel.Text = "Passes: Shadow -- | Streaming -- | Deferred -- | PostFX -- | UI -- ms";
            GpuPassesLabel.Text = "GPU: Shadow -- | Scene -- | Post -- | Particles -- | UI -- ms";
            GpuMemoryLabel.Text = FormatGpuMemory(
                Core.Rendering.GPU.GpuMemoryStats.TextureBytes, Core.Rendering.GPU.GpuMemoryStats.TextureCount,
                Core.Rendering.GPU.GpuMemoryStats.MeshBytes, Core.Rendering.GPU.GpuMemoryStats.MeshCount);
            return;
        }

        var latest = Profiler.Latest;
        double fps = Profiler.FPS;
        if (fps < 0.5 && latest.TotalFrameMs > 0.01)
            fps = 1000.0 / latest.TotalFrameMs;
        double avgMs = Profiler.AverageFrameMs();

        FpsLabel.Text = $"FPS: {FormatFps(fps)}";
        FrameTimeLabel.Text = $"Frame: {latest.TotalFrameMs:F1} ms";

        RenderLabel.Text = $"Render: {latest.RenderMs:F2} ms";
        PhysicsLabel.Text = $"Physics: {latest.PhysicsMs:F2} ms";
        string topHint = Profiler.LatestTopScriptCount > 0
            ? $"  [{Profiler.GetLatestTopScript(0).TypeName}]"
            : "";
        ScriptsLabel.Text = $"Scripts: {latest.ScriptsMs:F2} ms{topHint}";
        AudioLabel.Text = $"Audio: {latest.AudioMs:F2} ms";
        AnimLabel.Text = $"Anim: {latest.AnimationMs:F2} ms";

        DrawCallsLabel.Text = $"Draw Calls: {latest.DrawCalls}";
        TrianglesLabel.Text = $"Triangles: {latest.TriangleCount:N0}";
        BatchesLabel.Text = $"Batches: {latest.BatchCount}";

        GameObjectsLabel.Text = $"GameObjects: {latest.ActiveGameObjects}";
        CollidersLabel.Text = $"Colliders: {latest.ActiveColliders}";
        AvgFpsLabel.Text = $"Avg FPS: {FormatFps(avgMs > 0.01 ? 1000.0 / avgMs : fps)}";
        AvgFrameLabel.Text = $"Avg Frame: {avgMs:F1} ms";
        PlanetCountLabel.Text = $"Planets: {latest.PlanetCount}";
        PlanetChunksLabel.Text = $"Planet Chunks: {latest.PlanetChunkCount}";
        PlanetJobsLabel.Text = $"Planet Jobs: {latest.PlanetActiveJobs}/{latest.PlanetPendingJobs}";
        PlanetMsLabel.Text = $"Planet LOD/Render: {latest.PlanetLodMs:F2}/{latest.PlanetRenderMs:F2} ms";
        GcStatsLabel.Text = $"Alloc: {latest.AllocKbSmoothed:F1} KB/f ({latest.AllocKbThisFrame:F1}) | Heap: {latest.ManagedHeapMb:F1} MB | GC: {latest.GcGen0}/{latest.GcGen1}/{latest.GcGen2}";
        RenderPassesLabel.Text = $"Passes: Shadow {latest.ShadowMs:F2} | Streaming {latest.StreamingMs:F2} | Deferred {latest.DeferredMs:F2} | PostFX {latest.PostFxMs:F2} | UI {latest.UiMs:F2} ms";
        GpuPassesLabel.Text = latest.GpuTimingsAvailable
            ? $"GPU: Shadow {latest.GpuShadowMs:F2} | Scene {latest.GpuSceneMs:F2} | Post {latest.GpuPostMs:F2} | Particles {latest.GpuParticlesMs:F2} | UI {latest.GpuUiMs:F2} ms"
            : "GPU: timer queries unavailable on this context (or no play view rendering)";
        GpuMemoryLabel.Text = FormatGpuMemory(latest.TextureMemoryBytes, latest.TextureCount, latest.MeshMemoryBytes, latest.MeshCount);

        DrawGraph();
    }

    static string FormatGpuMemory(long textureBytes, int textureCount, long meshBytes, int meshCount)
    {
        const double mb = 1024.0 * 1024.0;
        return $"GPU memory (est.): Textures {textureBytes / mb:F1} MB ({textureCount}) | Meshes {meshBytes / mb:F1} MB ({meshCount}) | Total {(textureBytes + meshBytes) / mb:F1} MB";
    }

    private void RefreshScriptBreakdown()
    {
        if (!Profiler.SampleScripts)
        {
            ScriptFrameLabel.Text = "Script sampling is off.";
            return;
        }

        if (Profiler.LatestTopScriptCount == 0)
        {
            ScriptFrameLabel.Text = "Play the scene to see which behaviors use Update time.";
        }
        else
        {
            var sb = new System.Text.StringBuilder(256);
            sb.Append("Total  ").Append(Profiler.LatestScriptsMs.ToString("F2")).Append(" ms");
            for (int i = 0; i < Profiler.LatestTopScriptCount; i++)
            {
                sb.AppendLine();
                sb.Append(Profiler.FormatScriptCost(Profiler.GetLatestTopScript(i)));
            }
            ScriptFrameLabel.Text = sb.ToString();
        }

        if (Profiler.SpikeTopScriptCount == 0)
        {
            ScriptSpikeTitle.Text = "Last script spike";
            ScriptSpikeLabel.Text = "No spike over 8 ms yet.";
            return;
        }

        double age = Profiler.SpikeAgeSeconds;
        string ago = age < 0 ? "" : age < 1.0 ? "just now" : $"{age:F1}s ago";
        ScriptSpikeTitle.Text = $"Last script spike  {Profiler.SpikeScriptsMs:F1} ms  ({ago})";
        var spike = new System.Text.StringBuilder(256);
        for (int i = 0; i < Profiler.SpikeTopScriptCount; i++)
        {
            if (i > 0) spike.AppendLine();
            spike.Append(Profiler.FormatScriptCost(Profiler.GetSpikeTopScript(i)));
        }
        ScriptSpikeLabel.Text = spike.ToString();
    }

    static string FormatFps(double fps)
    {
        if (fps <= 0) return "0.0";
        if (fps < 10) return fps.ToString("0.0");
        return fps.ToString("F0");
    }

    private void DrawGraph()
    {
        GraphCanvas.Children.Clear();

        double w = GraphCanvas.Bounds.Width;
        double h = GraphCanvas.Bounds.Height;
        if (w < 10 || h < 10) return;

        int frameCount = Math.Min(Profiler.FrameCount, (int)w);
        if (frameCount < 2) return;

        // Find max frame time for scaling (cap at 33ms = 30fps minimum)
        double maxMs = 33.0;
        for (int i = 0; i < frameCount; i++)
        {
            var f = Profiler.GetFrame(i);
            if (f.TotalFrameMs > maxMs) maxMs = f.TotalFrameMs;
        }
        maxMs *= 1.1; // 10% headroom

        // Draw target lines
        DrawHorizontalLine(h, maxMs, 16.67, w, Brushes.Green, "60fps");   // 60 fps
        DrawHorizontalLine(h, maxMs, 33.33, w, Brushes.Yellow, "30fps");  // 30 fps

        // Draw frame time bars
        double barWidth = Math.Max(1, w / frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            var f = Profiler.GetFrame(frameCount - 1 - i);
            double barH = (f.TotalFrameMs / maxMs) * h;

            // Color based on frame time
            IBrush color;
            if (f.TotalFrameMs <= 16.67) color = Brushes.LimeGreen;
            else if (f.TotalFrameMs <= 33.33) color = Brushes.Orange;
            else color = Brushes.OrangeRed;

            var rect = new Rectangle
            {
                Width = Math.Max(1, barWidth - 1),
                Height = Math.Max(1, barH),
                Fill = color,
                Opacity = 0.7
            };
            Canvas.SetLeft(rect, i * barWidth);
            Canvas.SetTop(rect, h - barH);
            GraphCanvas.Children.Add(rect);
        }
    }

    private void DrawHorizontalLine(double canvasH, double maxMs, double targetMs,
                                     double canvasW, IBrush brush, string label)
    {
        double y = canvasH - (targetMs / maxMs) * canvasH;
        if (y < 0 || y > canvasH) return;

        var line = new Line
        {
            StartPoint = new Point(0, y),
            EndPoint = new Point(canvasW, y),
            Stroke = brush,
            StrokeThickness = 1,
            Opacity = 0.5,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 4 }
        };
        GraphCanvas.Children.Add(line);

        var text = new TextBlock
        {
            Text = label,
            Foreground = brush,
            FontSize = 10,
            Opacity = 0.7
        };
        Canvas.SetLeft(text, 4);
        Canvas.SetTop(text, y - 14);
        GraphCanvas.Children.Add(text);
    }
}
