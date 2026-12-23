#nullable enable
using System;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// Dynamic resolution controller. Scale moves in <see cref="Step"/> increments between the tier's min/max with
/// hysteresis and a cooldown, so render targets are reallocated rarely (targets are resized, not viewport-clipped).
/// Pixel cost is treated as proportional to scale².
/// </summary>
public sealed class DynamicResolution
{
    public const float Step = 0.05f;
    /// <summary>Over budget by more than this factor scales down.</summary>
    public const float DownThreshold = 1.05f;
    /// <summary>Under this fraction of the budget scales up.</summary>
    public const float UpThreshold = 0.80f;
    const int DownCooldownFrames = 10;
    const int UpCooldownFrames = 30;

    float _avgMs;
    int _cooldown;

    /// <summary>Current dynamic scale (multiplies the quality render scale).</summary>
    public float Scale { get; private set; } = 1f;

    /// <summary>Smoothed frame time fed to the controller.</summary>
    public float AverageMs => _avgMs;

    public void Reset(float scale = 1f)
    {
        Scale = scale;
        _avgMs = 0f;
        _cooldown = 0;
    }

    public static float Quantize(float s) => MathF.Round(s / Step) * Step;

    /// <summary>
    /// Feed one frame's GPU time (ms, ≤ 0 = no sample) and return the scale to render the next frame with.
    /// </summary>
    public float Update(float frameMs, float budgetMs, float minScale, float maxScale, bool enabled)
    {
        minScale = Math.Clamp(minScale, ProjectQualitySettings.MinDynamicScale, 1f);
        maxScale = Math.Clamp(maxScale, minScale, 1f);
        if (!enabled)
        {
            Reset(1f);
            return Scale;
        }
        Scale = Math.Clamp(Scale, minScale, maxScale);
        if (!(frameMs > 0f) || !float.IsFinite(frameMs) || !(budgetMs > 0f)) return Scale;

        _avgMs = _avgMs <= 0f ? frameMs : _avgMs * 0.85f + frameMs * 0.15f;
        if (_cooldown > 0)
        {
            _cooldown--;
            return Scale;
        }

        float ratio = _avgMs / budgetMs;
        if (ratio > DownThreshold)
        {
            float target = Scale * MathF.Sqrt(1f / ratio);
            float next = MathF.Min(MathF.Floor(target / Step) * Step, Quantize(Scale) - Step);
            Scale = Math.Clamp(next, minScale, maxScale);
            _cooldown = DownCooldownFrames;
            _avgMs = 0f;
        }
        else if (ratio < UpThreshold && Scale < maxScale)
        {
            Scale = Math.Clamp(Quantize(Scale) + Step, minScale, maxScale);
            _cooldown = UpCooldownFrames;
            _avgMs = 0f;
        }
        return Scale;
    }
}
