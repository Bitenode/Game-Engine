#nullable enable
using System;
using System.Threading;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// What a running <see cref="PlanetCubemapBaker"/> bake has finished so far. The bake hands out
/// batches of rows through it, nearest to <see cref="Focus"/> first; other threads read the
/// fraction done and the heights that are already final.
/// </summary>
public sealed class PlanetBakeProgress
{
    public const int RowsPerBatch = 128;

    readonly object _lock = new();
    PlanetSurfaceCubemap? _surface;
    byte[] _rowDone = Array.Empty<byte>();
    bool[] _batchTaken = Array.Empty<bool>();
    readonly int[] _rowsLeft = new int[6];
    long _done, _total, _restored;
    SN.Vector3 _focus = SN.Vector3.UnitY;

    /// <summary>Asked once per face before baking; true when the face was filled from disk.</summary>
    public Func<PlanetSurfaceCubemap, int, bool>? RestoreFace { get; set; }

    /// <summary>Called on a bake thread when the last row of a face is done.</summary>
    public Action<PlanetSurfaceCubemap, int>? FaceFinished { get; set; }

    /// <summary>Planet-local direction whose surroundings are baked first.</summary>
    public SN.Vector3 Focus
    {
        get { lock (_lock) return _focus; }
        set
        {
            float len = value.LengthSquared();
            if (!(len > 1e-12f) || float.IsInfinity(len))
                return;
            value /= MathF.Sqrt(len);
            lock (_lock) _focus = value;
        }
    }

    /// <summary>0 to 1, counting the height and splat texels and the climate map after them.</summary>
    public float Fraction
    {
        get
        {
            long total = Interlocked.Read(ref _total);
            return total <= 0 ? 0f : Math.Clamp((float)((double)Interlocked.Read(ref _done) / total), 0f, 1f);
        }
    }

    public long TexelsDone => Interlocked.Read(ref _done);
    public long TexelsTotal => Interlocked.Read(ref _total);

    /// <summary>Texels that came from disk and say nothing about how fast this bake runs.</summary>
    public long TexelsRestored => Interlocked.Read(ref _restored);

    internal void Begin(PlanetSurfaceCubemap surface, int climateResolution)
    {
        int res = surface.Resolution;
        int batches = (res + RowsPerBatch - 1) / RowsPerBatch;
        _rowDone = new byte[res * 6];
        _batchTaken = new bool[batches * 6];
        Array.Fill(_rowsLeft, res);
        Interlocked.Exchange(ref _done, 0);
        Interlocked.Exchange(ref _restored, 0);
        Interlocked.Exchange(ref _total, 6L * res * res + 6L * climateResolution * climateResolution);

        for (int face = 0; face < 6; face++)
        {
            if (RestoreFace?.Invoke(surface, face) != true)
                continue;
            Array.Fill(_rowDone, (byte)1, face * res, res);
            Array.Fill(_batchTaken, true, face * batches, batches);
            _rowsLeft[face] = 0;
            Interlocked.Add(ref _done, (long)res * res);
            Interlocked.Add(ref _restored, (long)res * res);
        }
        Volatile.Write(ref _surface, surface);
    }

    /// <summary>The unbaked rows closest to <see cref="Focus"/>. False when all are handed out.</summary>
    internal bool TryTakeBatch(out int face, out int firstRow, out int endRow)
    {
        int res = _surface!.Resolution;
        int batches = _batchTaken.Length / 6;
        PlanetSurfaceCubemap.ResolveFaceUV(Focus, out int focusFace, out _, out float focusV);
        var focus = Focus;
        int best = -1;
        float bestScore = float.MaxValue;
        for (int i = 0; i < _batchTaken.Length; i++)
        {
            if (_batchTaken[i]) continue;
            int f = i / batches;
            float v = MathF.Min(1f, ((i % batches) + 0.5f) * RowsPerBatch / res);
            // Finish the face in view, then a face that was started, then the nearest one.
            float score = f == focusFace
                ? MathF.Abs(v - focusV)
                : (_rowsLeft[f] < res ? 2f : 4f)
                  - SN.Vector3.Dot(focus, CubeSphereMath.CubemapTexelDirection(f, 0.5f, v));
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        if (best < 0)
        {
            face = firstRow = endRow = 0;
            return false;
        }
        _batchTaken[best] = true;
        face = best / batches;
        firstRow = (best % batches) * RowsPerBatch;
        endRow = Math.Min(res, firstRow + RowsPerBatch);
        return true;
    }

    internal void RowDone(int face, int row)
    {
        var surface = _surface!;
        int res = surface.Resolution;
        Volatile.Write(ref _rowDone[face * res + row], (byte)1);
        Interlocked.Add(ref _done, res);
        if (Interlocked.Decrement(ref _rowsLeft[face]) == 0)
            FaceFinished?.Invoke(surface, face);
    }

    internal void ClimateTexelsDone(int count) => Interlocked.Add(ref _done, count);

    /// <summary>
    /// Height of a texel this bake has already written. Chunks built meanwhile need exactly that
    /// number, and reading it here saves them the whole graph evaluation.
    /// </summary>
    public bool TryGetHeight(int resolution, int face, int x, int y, out float height)
    {
        var surface = Volatile.Read(ref _surface);
        if (surface != null && surface.Resolution == resolution
            && Volatile.Read(ref _rowDone[face * resolution + y]) != 0)
        {
            height = surface.Height[face][y * resolution + x];
            return true;
        }
        height = 0f;
        return false;
    }
}
