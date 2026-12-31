#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Game_Engine.Core.Diagnostics;
using Game_Engine.Core.Rendering;

namespace Game_Engine.Core
{
    /// <summary>
    /// Headless boot check used by <c>Engine.Player --smoke [frames]</c> and CI: load build.json and the
    /// startup scene without a window or GPU, run N simulation frames, and report the result as an exit code.
    /// </summary>
    public static class PlayerSmokeRunner
    {
        public sealed class Options
        {
            public string BuildJsonPath = "";
            public int Frames = 120;
            /// <summary>Fail when any Error is logged (default: only exceptions and a missing scene fail).</summary>
            public bool Strict;
            /// <summary>Optional path to write a JSON <see cref="SmokePerfReport"/>.</summary>
            public string? SmokeReportPath;
            /// <summary>Optional path to a JSON <see cref="SmokePerfBudget"/> to enforce.</summary>
            public string? SmokeBudgetPath;
            /// <summary>Optional in-memory <see cref="SmokePerfBudget"/> (takes precedence over <see cref="SmokeBudgetPath"/>).</summary>
            public SmokePerfBudget? Budget;
            public TextWriter? Output;
        }

        public sealed class Result
        {
            public int ExitCode;
            public int FramesRun;
            public int RootObjects;
            public string? Scene;
            public readonly List<string> Errors = new();
            public string? Failure;
            public SmokePerfReport? PerfReport;
            public SmokeBudgetResult? BudgetResult;
        }

        /// <summary>
        /// Parse <c>--smoke [frames]</c> / <c>--smoke=N</c> / <c>--smoke-strict</c> /
        /// <c>--smoke-report &lt;path&gt;</c> / <c>--smoke-budget &lt;path&gt;</c>. Null when absent.
        /// </summary>
        public static Options? TryParseArgs(string[] args)
        {
            Options? opts = null;
            string? path = null;
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (a.StartsWith("--smoke=", StringComparison.OrdinalIgnoreCase))
                {
                    opts ??= new Options();
                    if (int.TryParse(a["--smoke=".Length..], out var n)) opts.Frames = Math.Clamp(n, 1, 100000);
                }
                else if (string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase))
                {
                    opts ??= new Options();
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out var n))
                    {
                        opts.Frames = Math.Clamp(n, 1, 100000);
                        i++;
                    }
                }
                else if (string.Equals(a, "--smoke-strict", StringComparison.OrdinalIgnoreCase))
                {
                    opts ??= new Options();
                    opts.Strict = true;
                }
                else if (a.StartsWith("--smoke-report=", StringComparison.OrdinalIgnoreCase))
                {
                    opts ??= new Options();
                    var val = a["--smoke-report=".Length..].Trim();
                    if (val.Length > 0) opts.SmokeReportPath = val;
                }
                else if (string.Equals(a, "--smoke-report", StringComparison.OrdinalIgnoreCase))
                {
                    opts ??= new Options();
                    if (i + 1 < args.Length)
                    {
                        opts.SmokeReportPath = args[++i];
                    }
                }
                else if (a.StartsWith("--smoke-budget=", StringComparison.OrdinalIgnoreCase))
                {
                    opts ??= new Options();
                    var val = a["--smoke-budget=".Length..].Trim();
                    if (val.Length > 0) opts.SmokeBudgetPath = val;
                }
                else if (string.Equals(a, "--smoke-budget", StringComparison.OrdinalIgnoreCase))
                {
                    opts ??= new Options();
                    if (i + 1 < args.Length)
                    {
                        opts.SmokeBudgetPath = args[++i];
                    }
                }
                else if (path == null && !a.StartsWith("-", StringComparison.Ordinal) && File.Exists(a))
                {
                    path = Path.GetFullPath(a);
                }
            }
            if (opts != null && path != null)
                opts.BuildJsonPath = path;
            return opts;
        }

        public static Result Run(Options opts)
        {
            var result = new Result();
            var output = opts.Output ?? Console.Out;
            void OnLog(object? _, LogItem item)
            {
                if (item.Severity == LogSeverity.Error)
                    lock (result.Errors) result.Errors.Add(item.Message);
            }

            Log.Logged += OnLog;
            PlayerSimulation? sim = null;
            try
            {
                var buildJson = opts.BuildJsonPath;
                if (string.IsNullOrEmpty(buildJson))
                    buildJson = Path.Combine(AppContext.BaseDirectory, "Data", "build.json");
                if (!File.Exists(buildJson))
                    return Fail(result, output, $"build.json not found: {buildJson}");

                var cfg = PlayerBootstrap.Load(buildJson);
                result.Scene = cfg.StartupScene;
                result.RootObjects = SceneService.Root.Count;
                if (!string.IsNullOrEmpty(cfg.StartupScene) && string.IsNullOrEmpty(SceneService.CurrentScenePath))
                    return Fail(result, output, $"Startup scene '{cfg.StartupScene}' did not load.");

                var frameMs = new List<double>(Math.Max(1, opts.Frames));
                var frameWatch = new Stopwatch();

                sim = new PlayerSimulation();
                sim.Start();
                FrameProfile.StartWindow();
                long allocBefore = GC.GetTotalAllocatedBytes(false);

                for (int i = 0; i < opts.Frames; i++)
                {
                    frameWatch.Restart();
                    FrameProfile.Enter(FrameProfile.Part.Scripts);
                    sim.TickUpdate(1280, 720, pointerCapturedOrOver: false);
                    FrameProfile.Enter(FrameProfile.Part.SceneUpkeep);
                    EngineDispatcher.Drain();
                    FrameProfile.EndFrame();
                    frameWatch.Stop();

                    frameMs.Add(frameWatch.Elapsed.TotalMilliseconds);
                    result.FramesRun++;
                    Thread.Sleep(1);
                }

                long totalAllocated = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - allocBefore);
                var profileLines = FrameProfile.TakeReport();
                var partAvgMs = SmokePerfBudget.ParseFrameProfilePartAvgMs(profileLines);

                sim.Stop();
                sim = null;

                result.RootObjects = SceneService.Root.Count;

                int errorCount;
                lock (result.Errors) errorCount = result.Errors.Count;

                var report = SmokePerfReport.FromSamples(frameMs, totalAllocated, errorCount, partAvgMs, result.Scene);
                result.PerfReport = report;

                if (!string.IsNullOrWhiteSpace(opts.SmokeReportPath))
                {
                    report.SaveToFile(opts.SmokeReportPath);
                    output.WriteLine($"[Smoke] Wrote perf report: {Path.GetFullPath(opts.SmokeReportPath)}");
                }

                output.WriteLine(report.ToSummaryLine());

                SmokePerfBudget? budget = opts.Budget;
                if (budget == null && !string.IsNullOrWhiteSpace(opts.SmokeBudgetPath))
                {
                    if (!File.Exists(opts.SmokeBudgetPath))
                        return Fail(result, output, $"Smoke budget file not found: {opts.SmokeBudgetPath}");
                    budget = SmokePerfBudget.LoadFromFile(opts.SmokeBudgetPath);
                    if (budget == null)
                        return Fail(result, output, $"Smoke budget file is invalid: {opts.SmokeBudgetPath}");
                }

                if (budget != null)
                {
                    var eval = budget.Evaluate(report);
                    result.BudgetResult = eval;
                    if (!eval.Passed)
                        return Fail(result, output, "Performance budget violated: " + string.Join("; ", eval.Violations));
                }

                if (opts.Strict && errorCount > 0)
                    return Fail(result, output, $"{errorCount} error(s) logged (strict mode).");

                result.ExitCode = 0;
                output.WriteLine($"[Smoke] OK: scene '{result.Scene}', {result.RootObjects} root object(s), {result.FramesRun} frame(s), {errorCount} error(s) logged.");
                foreach (var e in result.Errors) output.WriteLine("[Smoke] error: " + e);
                return result;
            }
            catch (Exception ex)
            {
                return Fail(result, output, ex.ToString());
            }
            finally
            {
                try { sim?.Stop(); } catch { }
                Log.Logged -= OnLog;
            }
        }

        static Result Fail(Result result, TextWriter output, string why)
        {
            result.ExitCode = 1;
            result.Failure = why;
            output.WriteLine($"[Smoke] FAILED after {result.FramesRun} frame(s): {why}");
            foreach (var e in result.Errors) output.WriteLine("[Smoke] error: " + e);
            Log.Error("[Smoke] " + why);
            return result;
        }
    }
}
