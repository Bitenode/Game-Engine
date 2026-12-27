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
    /// <summary>One sample counts for at most this multiple of the average, so a single slow frame does not resize the targets.</summary>
    const float MaxSampleOverAverage = 1.5f;
    /// <summary>Going down again this soon after going up means the higher scale does not fit.</summary>
    const int FailedUpWindowFrames = 240;
    const int FailedUpHoldFrames = 240;
    const int MaxUpHoldFrames = 1920;

    float _avgMs;
    int _cooldown;
    int _framesSinceUp = int.MaxValue;
    int _upHold;
    int _nextUpHold = FailedUpHoldFrames;

    /// <summary>Current dynamic scale (multiplies the quality render scale).</summary>
    public float Scale { get; private set; } = 1f;

    /// <summary>Smoothed frame time fed to the controller.</summary>
    public float AverageMs => _avgMs;

    public void Reset(float scale = 1f)
    {
        Scale = scale;
        _avgMs = 0f;
        _cooldown = 0;
        _framesSinceUp = int.MaxValue;
        _upHold = 0;
        _nextUpHold = FailedUpHoldFrames;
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

        if (_framesSinceUp < int.MaxValue) _framesSinceUp++;
        if (_upHold > 0) _upHold--;
        _avgMs = _avgMs <= 0f ? frameMs : _avgMs * 0.85f + MathF.Min(frameMs, _avgMs * MaxSampleOverAverage) * 0.15f;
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
            if (_framesSinceUp <= FailedUpWindowFrames)
            {
                _upHold = _nextUpHold;
                _nextUpHold = Math.Min(_nextUpHold * 2, MaxUpHoldFrames);
            }
            else
            {
                _nextUpHold = FailedUpHoldFrames;
            }
            _framesSinceUp = int.MaxValue;
        }
        else if (ratio < UpThreshold && Scale < maxScale && _upHold == 0)
        {
            Scale = Math.Clamp(Quantize(Scale) + Step, minScale, maxScale);
            _cooldown = UpCooldownFrames;
            _avgMs = 0f;
            _framesSinceUp = 0;
        }
        return Scale;
    }
}
