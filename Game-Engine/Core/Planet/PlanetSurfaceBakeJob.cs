#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Game_Engine.Core.Biome;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

public enum PlanetBakePhase { Loading, Queued, Baking, Done, Failed, Stopped }

/// <summary>What the editor shows about one bake.</summary>
public readonly record struct PlanetBakeStatus(string Planet, PlanetBakePhase Phase, float Fraction, TimeSpan? Remaining);

/// <summary>
/// One surface bake, shared by every terrain that needs it. It is not owned by a
/// <c>PlanetTerrain</c>: pressing Stop reloads the scene and replaces the terrain, and the bake
/// started from zero each time. Now the new terrain claims the bake that is already running.
/// Finished faces go to disk as they land, so closing the editor does not lose them either.
/// </summary>
public sealed class PlanetSurfaceBakeJob
{
    /// <summary>How long a bake nobody claims keeps running. A scene reload takes a few seconds.</summary>
    public static TimeSpan UnclaimedGrace { get; set; } = TimeSpan.FromSeconds(30);

    static readonly object s_lock = new();
    static readonly Dictionary<string, PlanetSurfaceBakeJob> s_running = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, (WeakReference<PlanetSurfaceCubemap> Surface, WeakReference<PlanetClimateAtlas> Climate)> s_inMemory
        = new(StringComparer.OrdinalIgnoreCase);
    // One bake at a time: they use all the spare cores, and each holds about 1 GB.
    static readonly SemaphoreSlim s_bakeGate = new(1, 1);
    static readonly SemaphoreSlim s_loadGate = new(1, 1);

    readonly string _path;
    readonly int _resolution;
    readonly PlanetConfig _config;
    readonly BiomeMap _biomeMap;
    readonly PlanetNoiseCache _noise;
    readonly CancellationTokenSource _cancel = new();
    readonly TaskCompletionSource<PlanetCubemapBaker.BakeResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly List<Task> _faceSaves = new();
    readonly object _rateLock = new();
    int _claims;
    int _claimEpoch;
    long _bakeStarted;
    long _rateFrom, _rateTexels;
    double _texelsPerSecond;

    public string PlanetName { get; }
    public ulong Key { get; }
    public PlanetBakePhase Phase { get; private set; } = PlanetBakePhase.Loading;
    public PlanetBakeProgress Progress { get; } = new();

    /// <summary>True when the map was read from disk or memory instead of baked.</summary>
    public bool FromCache { get; private set; }

    /// <summary>Time spent baking, without the wait in the queue.</summary>
    public TimeSpan BakeTime { get; private set; }

    PlanetSurfaceBakeJob(string name, string path, ulong key, int resolution,
        PlanetConfig config, BiomeMap biomeMap, PlanetNoiseCache noise)
    {
        PlanetName = name;
        Key = key;
        _path = path;
        _resolution = resolution;
        _config = config;
        _biomeMap = biomeMap;
        _noise = noise;
    }

    /// <summary>True when <see cref="Claim"/> would not have to bake.</summary>
    public static bool IsAvailable(string path)
    {
        lock (s_lock)
            if (s_running.ContainsKey(path) || TryGetInMemory(path, out _))
                return true;
        return System.IO.File.Exists(path);
    }

    /// <summary>
    /// The bake for these settings: the one already under way, or a new one. Every claim is paired
    /// with one <see cref="Release"/>.
    /// </summary>
    public static PlanetSurfaceBakeJob Claim(string name, string path, ulong key, int resolution,
        PlanetConfig config, BiomeMap biomeMap, PlanetNoiseCache noise)
    {
        PlanetSurfaceBakeJob job;
        lock (s_lock)
        {
            if (s_running.TryGetValue(path, out var running) && !running._cancel.IsCancellationRequested)
            {
                running._claims++;
                running._claimEpoch++;
                return running;
            }
            job = new PlanetSurfaceBakeJob(name, path, key, resolution, config, biomeMap, noise) { _claims = 1 };
            s_running[path] = job;
        }
        _ = Task.Run(job.RunAsync);
        return job;
    }

    /// <summary>
    /// Let go of the bake. With <paramref name="settingsChanged"/> it stops at once when nobody else
    /// needs it; otherwise it goes on for <see cref="UnclaimedGrace"/> in case the scene is reloading.
    /// </summary>
    public void Release(bool settingsChanged)
    {
        int epoch;
        lock (s_lock)
        {
            if (--_claims > 0)
                return;
            epoch = ++_claimEpoch;
            if (settingsChanged)
            {
                _cancel.Cancel();
                return;
            }
        }
        _ = Task.Delay(UnclaimedGrace).ContinueWith(_ =>
        {
            lock (s_lock)
                if (_claims <= 0 && _claimEpoch == epoch)
                    _cancel.Cancel();
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// The finished maps, as a copy whose digs belong to the caller. Faults when the bake failed,
    /// is cancelled when it was stopped.
    /// </summary>
    public async Task<PlanetCubemapBaker.BakeResult> GetResultAsync()
    {
        var baked = await _result.Task.ConfigureAwait(false);
        var mine = new PlanetCubemapBaker.BakeResult(baked.Surface.ShareBaked(), baked.Climate);
        lock (s_lock)
            s_inMemory[_path] = (new(mine.Surface), new(mine.Climate));
        return mine;
    }

    static bool TryGetInMemory(string path, out PlanetCubemapBaker.BakeResult result)
    {
        if (s_inMemory.TryGetValue(path, out var known)
            && known.Surface.TryGetTarget(out var surface) && known.Climate.TryGetTarget(out var climate))
        {
            result = new PlanetCubemapBaker.BakeResult(surface, climate);
            return true;
        }
        result = default;
        return false;
    }

    async Task RunAsync()
    {
        var ct = _cancel.Token;
        try
        {
            if (!await TryLoadAsync(ct).ConfigureAwait(false))
            {
                Phase = PlanetBakePhase.Queued;
                await s_bakeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await Task.Factory.StartNew(() => Bake(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                        .ConfigureAwait(false);
                }
                finally
                {
                    s_bakeGate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            Phase = PlanetBakePhase.Stopped;
            Log.Info($"[PlanetBake] {PlanetName}: stopped at {Progress.Fraction * 100f:F0}%. Finished faces are kept.");
            _result.TrySetCanceled();
        }
        catch (Exception ex)
        {
            Phase = PlanetBakePhase.Failed;
            _result.TrySetException(ex);
            // Nobody may be waiting any more; the terrain reports it when someone is.
            _ = _result.Task.Exception;
        }
        finally
        {
            lock (s_lock)
                if (s_running.TryGetValue(_path, out var mine) && ReferenceEquals(mine, this))
                    s_running.Remove(_path);
        }
    }

    async Task<bool> TryLoadAsync(CancellationToken ct)
    {
        PlanetCubemapBaker.BakeResult loaded;
        lock (s_lock)
            FromCache = TryGetInMemory(_path, out loaded);
        if (!FromCache)
        {
            // Bakes are not held up by this: another planet's file is read while one is baking.
            await s_loadGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                FromCache = PlanetBakeCacheIO.TryLoad(_path, _config, _resolution, out loaded, out var reason);
                if (!FromCache)
                    Log.Info($"[PlanetBake] {PlanetName}: saved bake not used ({reason}): {_path}");
            }
            finally
            {
                s_loadGate.Release();
            }
            if (!FromCache)
                return false;
            PlanetBakeCacheIO.Touch(_path);
        }
        Phase = PlanetBakePhase.Done;
        _result.TrySetResult(loaded);
        return true;
    }

    void Bake(CancellationToken ct)
    {
        PlanetBakeCacheIO.DeleteAbandonedFaces(_path);
        int restored = 0;
        Progress.RestoreFace = (surface, face) =>
        {
            bool ok = PlanetBakeCacheIO.TryLoadFace(_path, Key, surface, face);
            if (ok) restored++;
            return ok;
        };
        Progress.FaceFinished = (surface, face) =>
        {
            var save = Task.Run(() => PlanetBakeCacheIO.TrySaveFace(_path, Key, surface, face));
            lock (_faceSaves)
                _faceSaves.Add(save);
        };
        Phase = PlanetBakePhase.Baking;
        _bakeStarted = Stopwatch.GetTimestamp();
        Log.Info($"[PlanetBake] {PlanetName}: baking a {_resolution} surface map.");

        var baked = PlanetCubemapBaker.Bake(_config, _biomeMap, _noise, _resolution, null, ct, Progress);
        BakeTime = Stopwatch.GetElapsedTime(_bakeStarted);
        if (restored > 0)
            Log.Info($"[PlanetBake] {PlanetName}: {restored} of 6 faces came from an earlier bake.");
        Phase = PlanetBakePhase.Done;
        _result.TrySetResult(baked);

        // The arrays are final (digs go to HeightDelta, which is not written), so the terrain can
        // use them while up to 310 MB goes to disk.
        if (!PlanetBakeCacheIO.TrySave(_path, Key, _resolution, baked, out var error))
        {
            Log.Warning($"[PlanetBake] {PlanetName}: could not save the bake: {error}");
            return;
        }
        Task[] saves;
        lock (_faceSaves)
            saves = _faceSaves.ToArray();
        Task.WaitAll(saves);
        PlanetBakeCacheIO.DeleteFaces(_path);
    }

    /// <summary>Time left at the speed of the last half minute, or null until that is known.</summary>
    TimeSpan? EstimateRemaining()
    {
        if (Phase != PlanetBakePhase.Baking)
            return null;
        lock (_rateLock)
        {
            long now = Stopwatch.GetTimestamp();
            long texels = Progress.TexelsDone - Progress.TexelsRestored;
            if (_rateFrom == 0)
            {
                _rateFrom = now;
                _rateTexels = texels;
                return null;
            }
            double seconds = Stopwatch.GetElapsedTime(_rateFrom, now).TotalSeconds;
            double rate = seconds >= 5 ? (texels - _rateTexels) / seconds : 0;
            if (seconds >= 30 || (_texelsPerSecond <= 0 && seconds >= 5))
            {
                _texelsPerSecond = rate;
                _rateFrom = now;
                _rateTexels = texels;
            }
            if (_texelsPerSecond <= 1)
                return null;
            return TimeSpan.FromSeconds((Progress.TexelsTotal - Progress.TexelsDone) / _texelsPerSecond);
        }
    }

    public PlanetBakeStatus GetStatus() => new(PlanetName, Phase, Progress.Fraction, EstimateRemaining());

    /// <summary>Bakes under way, the running one first. Empty when every planet has its surface.</summary>
    public static PlanetBakeStatus[] GetActive()
    {
        PlanetSurfaceBakeJob[] jobs;
        lock (s_lock)
        {
            if (s_running.Count == 0)
                return Array.Empty<PlanetBakeStatus>();
            jobs = new PlanetSurfaceBakeJob[s_running.Count];
            s_running.Values.CopyTo(jobs, 0);
        }
        var list = new List<PlanetBakeStatus>(jobs.Length);
        foreach (var job in jobs)
            if (job.Phase is PlanetBakePhase.Loading or PlanetBakePhase.Queued or PlanetBakePhase.Baking)
                list.Add(job.GetStatus());
        list.Sort((a, b) => b.Phase.CompareTo(a.Phase));
        return list.ToArray();
    }

    /// <summary>One line for the editor's top bar, or null when nothing is baking.</summary>
    public static string? Describe(PlanetBakeStatus[] active)
    {
        if (active.Length == 0)
            return null;
        var first = active[0];
        string text = first.Phase switch
        {
            PlanetBakePhase.Baking => $"Baking {first.Planet} {(int)(first.Fraction * 100f)}%{DescribeRemaining(first.Remaining)}",
            PlanetBakePhase.Loading => $"Loading {first.Planet} surface",
            _ => $"{first.Planet} waiting to bake",
        };
        return active.Length > 1 ? $"{text} (+{active.Length - 1} more)" : text;
    }

    static string DescribeRemaining(TimeSpan? remaining)
    {
        if (remaining is not { } left)
            return "";
        if (left.TotalSeconds < 60)
            return ", under a minute left";
        return $", about {Math.Ceiling(left.TotalMinutes):F0} min left";
    }
}
