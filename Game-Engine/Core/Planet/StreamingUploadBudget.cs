#nullable enable
using System;
using System.Diagnostics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Per-frame main-thread time and item budget for planet chunk mesh/collider applies and life/vegetation streaming.
/// Guarantees at least one item progresses per frame so initial loading never starves, while preventing
/// high-speed spacecraft flight or rapid camera pans from dumping unbounded work onto one frame.
/// </summary>
public sealed class StreamingUploadBudget
{
    public const double DefaultFrameBudgetMs = 3.5;
    public const float HighSpeedFlightThresholdMps = 60f;

    readonly long _startTimestamp;
    readonly double _budgetMs;
    readonly int _maxItems;
    int _itemsApplied;

    public double BudgetMs => _budgetMs;
    public int MaxItems => _maxItems;
    public int ItemsApplied => _itemsApplied;
    public double ElapsedMs => Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds;

    public StreamingUploadBudget(double budgetMs, int maxItems)
    {
        _budgetMs = Math.Max(0.1, budgetMs);
        _maxItems = Math.Max(1, maxItems);
        _startTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Compute an adaptive per-frame item cap and ms budget based on camera travel speed.
    /// High-speed spacecraft flight trims per-frame chunk applies so frame pacing stays smooth.
    /// </summary>
    public static StreamingUploadBudget ForPlanetFrame(
        int baseMaxApplies,
        float cameraSpeedMps,
        double baseBudgetMs = DefaultFrameBudgetMs,
        bool isInitialBootstrap = false)
    {
        int cap = Math.Max(1, baseMaxApplies);
        double ms = Math.Max(0.5, baseBudgetMs);

        if (isInitialBootstrap)
            return new StreamingUploadBudget(ms * 3.0, Math.Max(cap, 8));

        if (cameraSpeedMps > HighSpeedFlightThresholdMps)
        {
            // Scale down applies gently during fast flight (60..400 m/s -> 1.0..0.35).
            float t = Math.Clamp((cameraSpeedMps - HighSpeedFlightThresholdMps) / 340f, 0f, 1f);
            float scale = 1f - 0.65f * t;
            cap = Math.Max(1, (int)MathF.Round(cap * scale));
            ms = Math.Max(1.0, ms * (1.0 - 0.45 * t));
        }

        return new StreamingUploadBudget(ms, cap);
    }

    /// <summary>
    /// Returns true if another upload/apply may run this frame.
    /// Always permits the first item so loading never stalls on a slow machine.
    /// </summary>
    public bool CanContinue(double? elapsedMsOverride = null)
    {
        if (_itemsApplied >= _maxItems)
            return false;
        if (_itemsApplied == 0)
            return true;
        double elapsed = elapsedMsOverride ?? ElapsedMs;
        return elapsed < _budgetMs;
    }

    public void RecordItem() => _itemsApplied++;
}
