using System;
using System.IO;
using System.Runtime.CompilerServices;
using Game_Engine.Core;

namespace Engine.Tests;

/// <summary>Keeps tests from writing the user's real trust store (ProjectService.CreateNew trusts new projects).</summary>
internal static class PipelineTestIsolation
{
    [ModuleInitializer]
    internal static void Init()
    {
        ProjectTrust.StorePath = Path.Combine(Path.GetTempPath(), "ge_tests_trust_" + Environment.ProcessId + ".json");
    }
}
