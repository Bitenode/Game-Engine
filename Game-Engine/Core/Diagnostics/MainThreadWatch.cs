#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Game_Engine.Core.Diagnostics;

/// <summary>
/// Names what the UI/game thread is doing, so a multi-second stall can be attributed
/// without a profiler attached. Hosts call <see cref="Enter"/> at the start of each
/// distinct block (game update, game render, scene render, ...) and <see cref="Leave"/>
/// when the thread goes back to the dispatcher. A background thread reports two things:
/// <list type="bullet">
/// <item>the thread made no call for <see cref="StallMs"/>: it is blocked, and the section
/// it was in is named;</item>
/// <item>the thread kept working but the <see cref="GameUpdateSection"/> did not run for
/// <see cref="StallMs"/>: the game timer is being starved, and the sections that ran in
/// the meantime are listed with their counts and total time.</item>
/// </list>
/// Both are followed by a line when the thread comes back, with how long it was gone and
/// whether the process was busy (CPU) or waiting during that time.
/// </summary>
public static class MainThreadWatch
{
    /// <summary>Silence this long is reported as a stall.</summary>
    public const int StallMs = 1000;
    /// <summary>The section whose absence means the game is not advancing.</summary>
    public const string GameUpdateSection = "game update";
    const int MaxReports = 40;

    static readonly object s_gate = new();
    static readonly Dictionary<string, (long Ticks, int Count)> s_sinceUpdate = new(StringComparer.Ordinal);
    static string s_section = "startup";
    static long s_sectionSince;
    static long s_lastMark;
    static long s_lastGameUpdate;
    static int s_started;
    static int s_reports;
    static Thread? s_thread;

    /// <summary>The thread started doing <paramref name="section"/>. Main thread only.</summary>
    public static void Enter(string section)
    {
        long now = Stopwatch.GetTimestamp();
        lock (s_gate)
        {
            long prevSince = s_sectionSince;
            if (prevSince != 0)
            {
                s_sinceUpdate.TryGetValue(s_section, out var acc);
                s_sinceUpdate[s_section] = (acc.Ticks + (now - prevSince), acc.Count + 1);
            }
            if (section == GameUpdateSection)
            {
                s_sinceUpdate.Clear();
                s_lastGameUpdate = now;
            }
            s_section = section;
            s_sectionSince = now;
            s_lastMark = now;
        }
        if (s_started == 0 && Interlocked.Exchange(ref s_started, 1) == 0)
            Start();
    }

    /// <summary>The thread is handing control back to the dispatcher.</summary>
    public static void Leave() => Enter("dispatcher");

    /// <summary>Play stopped or paused: the game update is not expected to run.</summary>
    public static void GameUpdateNotExpected()
    {
        lock (s_gate)
        {
            s_lastGameUpdate = 0;
            s_sinceUpdate.Clear();
        }
    }

    static void Start()
    {
        s_thread = new Thread(Loop) { IsBackground = true, Name = "MainThreadWatch" };
        s_thread.Start();
    }

    static void Loop()
    {
        Process? proc = null;
        try { proc = Process.GetCurrentProcess(); } catch { }
        double msPerTick = 1000.0 / Stopwatch.Frequency;
        // "blocked": no Enter at all. "starved": Enters happen, game update does not.
        bool blocked = false, starved = false;
        long blockedMark = 0, starvedMark = 0;
        string blockedSection = "";
        TimeSpan cpuAt = TimeSpan.Zero, gcAt = TimeSpan.Zero;
        int gen2At = 0;
        while (true)
        {
            Thread.Sleep(200);
            long now = Stopwatch.GetTimestamp();
            long last, lastUpdate, sectionSince;
            string section;
            lock (s_gate)
            {
                last = s_lastMark;
                lastUpdate = s_lastGameUpdate;
                sectionSince = s_sectionSince;
                section = s_section;
            }
            if (last == 0) continue;

            double silentMs = (now - last) * msPerTick;
            if (!blocked)
            {
                if (silentMs >= StallMs)
                {
                    blocked = true;
                    blockedMark = last;
                    blockedSection = section == "game render" ? section + " / " + Rendering.FrameProfile.CurrentPartName : section;
                    Snapshot(proc, ref cpuAt, ref gcAt, ref gen2At);
                    Report($"[MainThread] no progress for {silentMs:0} ms; running '{blockedSection}' for {(now - sectionSince) * msPerTick:0} ms"
                        + $" (gc pause so far {gcAt.TotalMilliseconds:0} ms, heap {GC.GetTotalMemory(false) / 1048576} MB, pool {ThreadPool.ThreadCount} threads / {ThreadPool.PendingWorkItemCount} queued)");
                }
            }
            else if (last != blockedMark)
            {
                blocked = false;
                Report($"[MainThread] back after {(last - blockedMark) * msPerTick:0} ms blocked in '{blockedSection}'; now '{section}'." + Since(proc, (last - blockedMark) * msPerTick, cpuAt, gcAt, gen2At));
            }

            // Starvation only matters once the game has ticked at all (Play), and is not
            // double-reported while the thread is outright blocked.
            if (lastUpdate == 0) continue;
            double sinceUpdateMs = (now - lastUpdate) * msPerTick;
            if (!starved)
            {
                if (sinceUpdateMs >= StallMs && !blocked)
                {
                    starved = true;
                    starvedMark = lastUpdate;
                    Snapshot(proc, ref cpuAt, ref gcAt, ref gen2At);
                    Report($"[MainThread] '{GameUpdateSection}' has not run for {sinceUpdateMs:0} ms while the thread kept working; meanwhile: {Meanwhile(msPerTick)}");
                }
            }
            else if (lastUpdate != starvedMark)
            {
                starved = false;
                double starvedMs = (lastUpdate - starvedMark) * msPerTick;
                Report($"[MainThread] '{GameUpdateSection}' ran again after {starvedMs:0} ms." + Since(proc, starvedMs, cpuAt, gcAt, gen2At));
            }
        }
    }

    static string Meanwhile(double msPerTick)
    {
        var sb = new StringBuilder(160);
        lock (s_gate)
        {
            var items = new List<KeyValuePair<string, (long Ticks, int Count)>>(s_sinceUpdate);
            items.Sort((a, b) => b.Value.Ticks.CompareTo(a.Value.Ticks));
            for (int i = 0; i < items.Count && i < 6; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(items[i].Key).Append(' ').Append(items[i].Value.Count).Append("x ").Append((items[i].Value.Ticks * msPerTick).ToString("0")).Append(" ms");
            }
            if (items.Count == 0)
                sb.Append("nothing recorded");
            sb.Append("; now in '").Append(s_section).Append('\'');
        }
        return sb.ToString();
    }

    static void Snapshot(Process? proc, ref TimeSpan cpu, ref TimeSpan gc, ref int gen2)
    {
        gc = GC.GetTotalPauseDuration();
        gen2 = GC.CollectionCount(2);
        try { proc?.Refresh(); cpu = proc?.TotalProcessorTime ?? TimeSpan.Zero; } catch { cpu = TimeSpan.Zero; }
    }

    static string Since(Process? proc, double wallMs, TimeSpan cpuAt, TimeSpan gcAt, int gen2At)
    {
        double cpuMs = 0;
        try { proc?.Refresh(); cpuMs = ((proc?.TotalProcessorTime ?? TimeSpan.Zero) - cpuAt).TotalMilliseconds; } catch { }
        double gcMs = (GC.GetTotalPauseDuration() - gcAt).TotalMilliseconds;
        return $" During that time: process CPU {cpuMs:0} ms ({cpuMs / Math.Max(1.0, wallMs):0.0} cores), GC paused {gcMs:0} ms, gen2 collections {GC.CollectionCount(2) - gen2At}.";
    }

    static void Report(string line)
    {
        if (s_reports >= MaxReports) return;
        s_reports++;
        Log.Warning(line);
    }
}
