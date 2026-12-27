#nullable enable
using System;
using System.Globalization;

namespace Game_Engine.NativeHost;

/// <summary>Summary of a window of present-to-present intervals.</summary>
public readonly record struct FramePacingSnapshot(
    int Count, double MeanMs, double MinMs, double P50Ms, double P95Ms, double P99Ms, double MaxMs,
    double StdDevMs, double Fps, int Hitches, double TargetMs)
{
    public override string ToString()
    {
        var c = CultureInfo.InvariantCulture;
        string target = TargetMs > 0
            ? string.Format(c, ", target {0:F2} ms, {1} hitch(es) > 1.5x target", TargetMs, Hitches)
            : "";
        return string.Format(c,
            "{0} frames, {1:F1} fps, mean {2:F2} ms, min {3:F2}, p50 {4:F2}, p95 {5:F2}, p99 {6:F2}, max {7:F2}, sd {8:F2}{9}",
            Count, Fps, MeanMs, MinMs, P50Ms, P95Ms, P99Ms, MaxMs, StdDevMs, target);
    }
}

/// <summary>
/// Ring buffer of frame intervals (milliseconds between consecutive presents). A hitch is an interval longer
/// than 1.5x the target period (one refresh at vsync, or the frame cap).
/// </summary>
public sealed class FramePacingStats
{
    readonly double[] _samples;
    int _count, _next;

    public FramePacingStats(int capacity = 1200)
    {
        _samples = new double[Math.Max(8, capacity)];
    }

    public int Count => _count;

    public void Add(double intervalMs)
    {
        if (double.IsNaN(intervalMs) || intervalMs < 0) return;
        _samples[_next] = intervalMs;
        _next = (_next + 1) % _samples.Length;
        if (_count < _samples.Length) _count++;
    }

    public void Clear()
    {
        _count = 0;
        _next = 0;
    }

    /// <param name="targetMs">Expected interval (0 = unknown; hitches are not counted).</param>
    public FramePacingSnapshot Snapshot(double targetMs = 0)
    {
        if (_count == 0) return new FramePacingSnapshot(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, targetMs);

        var sorted = new double[_count];
        Array.Copy(_samples, sorted, _count);
        Array.Sort(sorted);

        double sum = 0;
        foreach (var s in sorted) sum += s;
        double mean = sum / _count;
        double var = 0;
        foreach (var s in sorted) var += (s - mean) * (s - mean);
        double sd = Math.Sqrt(var / _count);

        int hitches = 0;
        if (targetMs > 0)
        {
            double limit = targetMs * 1.5;
            foreach (var s in sorted)
                if (s > limit) hitches++;
        }

        return new FramePacingSnapshot(
            _count, mean, sorted[0], Percentile(sorted, 0.50), Percentile(sorted, 0.95), Percentile(sorted, 0.99),
            sorted[^1], sd, mean > 0 ? 1000.0 / mean : 0, hitches, targetMs);
    }

    /// <summary>Nearest-rank percentile of an ascending array.</summary>
    static double Percentile(double[] sorted, double p)
    {
        int rank = (int)Math.Ceiling(p * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }
}
