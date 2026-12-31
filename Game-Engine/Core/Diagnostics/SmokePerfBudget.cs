#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Game_Engine.Core.Diagnostics;

/// <summary>
/// JSON-serializable performance &amp; regression report emitted by automated smoke runs.
/// </summary>
public sealed class SmokePerfReport
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string? Scene { get; set; }
    public int FramesMeasured { get; set; }
    public double AvgFrameMs { get; set; }
    public double P95FrameMs { get; set; }
    public double MaxFrameMs { get; set; }
    public long TotalAllocatedBytes { get; set; }
    public double BytesPerFrame { get; set; }
    public int ErrorCount { get; set; }
    public Dictionary<string, double> PartAvgMs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Build a report from raw per-frame millisecond timings and GC allocation totals.</summary>
    public static SmokePerfReport FromSamples(
        IReadOnlyList<double> frameMsSamples,
        long totalAllocatedBytes,
        int errorCount,
        Dictionary<string, double>? partAvgMs = null,
        string? scene = null)
    {
        var report = new SmokePerfReport
        {
            Scene = scene,
            FramesMeasured = frameMsSamples?.Count ?? 0,
            TotalAllocatedBytes = Math.Max(0L, totalAllocatedBytes),
            ErrorCount = Math.Max(0, errorCount),
            PartAvgMs = partAvgMs != null
                ? new Dictionary<string, double>(partAvgMs, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        };

        if (frameMsSamples == null || frameMsSamples.Count == 0)
            return report;

        double sum = 0.0;
        double max = 0.0;
        var sorted = new double[frameMsSamples.Count];
        for (int i = 0; i < frameMsSamples.Count; i++)
        {
            double v = Math.Max(0.0, frameMsSamples[i]);
            sorted[i] = v;
            sum += v;
            if (v > max) max = v;
        }

        Array.Sort(sorted);
        int p95Index = Math.Clamp((int)Math.Ceiling(0.95 * sorted.Length) - 1, 0, sorted.Length - 1);

        report.AvgFrameMs = sum / sorted.Length;
        report.P95FrameMs = sorted[p95Index];
        report.MaxFrameMs = max;
        report.BytesPerFrame = (double)report.TotalAllocatedBytes / sorted.Length;
        return report;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static SmokePerfReport? FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<SmokePerfReport>(json, JsonOptions);
    }

    public void SaveToFile(string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, ToJson());
    }

    public string ToSummaryLine()
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "[SmokePerf] frames={0}, avg={1:F2}ms, p95={2:F2}ms, max={3:F2}ms, alloc={4:F0}B/frame ({5}B total), errors={6}",
            FramesMeasured, AvgFrameMs, P95FrameMs, MaxFrameMs, BytesPerFrame, TotalAllocatedBytes, ErrorCount);
    }
}

/// <summary>Result of evaluating a <see cref="SmokePerfReport"/> against a <see cref="SmokePerfBudget"/>.</summary>
public sealed class SmokeBudgetResult
{
    public List<string> Violations { get; set; } = new();
    public bool Passed => Violations.Count == 0;
}

/// <summary>
/// Thresholds for automated CI smoke runs. Any null numeric threshold is ignored.
/// </summary>
public sealed class SmokePerfBudget
{
    public double? MaxAvgFrameMs { get; set; }
    public double? MaxP95FrameMs { get; set; }
    public double? MaxMaxFrameMs { get; set; }
    public double? MaxBytesPerFrame { get; set; }
    public bool AllowErrors { get; set; }
    public Dictionary<string, double>? MaxPartAvgMs { get; set; }

    /// <summary>Evaluate <paramref name="report"/> against configured thresholds.</summary>
    public SmokeBudgetResult Evaluate(SmokePerfReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var result = new SmokeBudgetResult();

        if (MaxAvgFrameMs.HasValue && report.AvgFrameMs > MaxAvgFrameMs.Value)
        {
            result.Violations.Add(string.Format(
                CultureInfo.InvariantCulture,
                "AvgFrameMs {0:F2} ms exceeds budget {1:F2} ms.",
                report.AvgFrameMs, MaxAvgFrameMs.Value));
        }

        if (MaxP95FrameMs.HasValue && report.P95FrameMs > MaxP95FrameMs.Value)
        {
            result.Violations.Add(string.Format(
                CultureInfo.InvariantCulture,
                "P95FrameMs {0:F2} ms exceeds budget {1:F2} ms.",
                report.P95FrameMs, MaxP95FrameMs.Value));
        }

        if (MaxMaxFrameMs.HasValue && report.MaxFrameMs > MaxMaxFrameMs.Value)
        {
            result.Violations.Add(string.Format(
                CultureInfo.InvariantCulture,
                "MaxFrameMs {0:F2} ms exceeds budget {1:F2} ms.",
                report.MaxFrameMs, MaxMaxFrameMs.Value));
        }

        if (MaxBytesPerFrame.HasValue && report.BytesPerFrame > MaxBytesPerFrame.Value)
        {
            result.Violations.Add(string.Format(
                CultureInfo.InvariantCulture,
                "BytesPerFrame {0:F0} B exceeds budget {1:F0} B.",
                report.BytesPerFrame, MaxBytesPerFrame.Value));
        }

        if (!AllowErrors && report.ErrorCount > 0)
        {
            result.Violations.Add(string.Format(
                CultureInfo.InvariantCulture,
                "ErrorCount {0} exceeds budget (AllowErrors=false).",
                report.ErrorCount));
        }

        if (MaxPartAvgMs != null && report.PartAvgMs != null)
        {
            foreach (var kv in MaxPartAvgMs)
            {
                if (report.PartAvgMs.TryGetValue(kv.Key, out double actual) && actual > kv.Value)
                {
                    result.Violations.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "Part '{0}' avg {1:F2} ms exceeds budget {2:F2} ms.",
                        kv.Key, actual, kv.Value));
                }
            }
        }

        return result;
    }

    public string ToJson() => JsonSerializer.Serialize(this, SmokePerfReport.JsonOptions);

    public static SmokePerfBudget? FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<SmokePerfBudget>(json, SmokePerfReport.JsonOptions);
    }

    public static SmokePerfBudget? LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        return FromJson(File.ReadAllText(path));
    }

    /// <summary>
    /// Extract per-part average milliseconds from <see cref="Rendering.FrameProfile.TakeReport"/> output.
    /// Expected first-line format: <c>"by part, ms per frame: scripts 1.2, scene upkeep 0.3"</c>.
    /// </summary>
    public static Dictionary<string, double> ParseFrameProfilePartAvgMs(IEnumerable<string>? reportLines)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (reportLines == null) return result;

        const string prefix = "by part, ms per frame:";
        foreach (var line in reportLines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            int idx = line.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;

            var body = line[(idx + prefix.Length)..].Trim();
            if (body.StartsWith("nothing above", StringComparison.OrdinalIgnoreCase))
                break;

            foreach (var rawPart in body.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = rawPart.Trim();
                int lastSpace = entry.LastIndexOf(' ');
                if (lastSpace <= 0 || lastSpace >= entry.Length - 1) continue;

                var name = entry[..lastSpace].Trim();
                var numStr = entry[(lastSpace + 1)..].Trim();
                if (name.Length > 0 && double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms))
                    result[name] = ms;
            }
            break;
        }

        return result;
    }
}
