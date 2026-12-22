using System;
using System.IO;
using System.Linq;
using Game_Engine.Core.Blueprint;
using Xunit;

namespace Engine.Tests;

/// <summary>
/// Runs the in-editor smoke-check suites headlessly. BiomeGraphSmokeChecks is covered in
/// <see cref="SerializationTests.BiomeGraphSmokeChecks_PassWithoutGpu"/>.
/// </summary>
[Collection("EngineStaticState")]
public sealed class SmokeChecksTests : IDisposable
{
    public void Dispose()
    {
        foreach (var name in new[] { "ge_bp_smoke_v1.blueprint", "ge_bp_smoke_v2.blueprint" })
        {
            var p = Path.Combine(Path.GetTempPath(), name);
            try { if (File.Exists(p)) File.Delete(p); } catch { }
            try { if (File.Exists(p + ".bak")) File.Delete(p + ".bak"); } catch { }
        }
    }

    [Fact]
    public void BlueprintSmokeChecks_RunAll_ReportsNoFailures()
    {
        string report = BlueprintSmokeChecks.RunAll();

        var failures = report.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("FAIL")).ToList();
        Assert.True(failures.Count == 0, "Blueprint smoke failures:\n" + string.Join("\n", failures));
        Assert.Contains("PASS ", report);
        Assert.Contains("ALL SMOKE CHECKS PASSED", report);
    }
}
