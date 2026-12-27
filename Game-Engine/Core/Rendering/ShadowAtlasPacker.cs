#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>Square tile of a <see cref="ShadowAtlasPacker"/> in texels (GL viewport space, origin bottom-left).</summary>
public readonly struct ShadowAtlasRect : IEquatable<ShadowAtlasRect>
{
    public readonly int X;
    public readonly int Y;
    public readonly int Size;

    public ShadowAtlasRect(int x, int y, int size)
    {
        X = x;
        Y = y;
        Size = size;
    }

    public bool IsEmpty => Size <= 0;

    public bool Overlaps(in ShadowAtlasRect o)
        => !IsEmpty && !o.IsEmpty && X < o.X + o.Size && o.X < X + Size && Y < o.Y + o.Size && o.Y < Y + Size;

    /// <summary>Normalized rectangle: xy = origin, zw = size (matches <c>uLocalShadowRect</c>).</summary>
    public SN.Vector4 ToUv(int atlasSize)
    {
        if (atlasSize <= 0) return SN.Vector4.Zero;
        float inv = 1f / atlasSize;
        return new SN.Vector4(X * inv, Y * inv, Size * inv, Size * inv);
    }

    public bool Equals(ShadowAtlasRect o) => X == o.X && Y == o.Y && Size == o.Size;
    public override bool Equals(object? obj) => obj is ShadowAtlasRect o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(X, Y, Size);
    public static bool operator ==(ShadowAtlasRect a, ShadowAtlasRect b) => a.Equals(b);
    public static bool operator !=(ShadowAtlasRect a, ShadowAtlasRect b) => !a.Equals(b);
    public override string ToString() => $"({X},{Y}) {Size}";
}

/// <summary>
/// Buddy-style allocator for square power-of-two tiles in a square shadow atlas. Tiles are aligned to
/// their own size and placed first-fit in Morton (Z) order, so allocating in descending size order
/// always succeeds while the total area fits. Smallest tile = <see cref="AtlasSize"/> / <see cref="CellsPerSide"/>.
/// GL-free and deterministic.
/// </summary>
public sealed class ShadowAtlasPacker
{
    public const int CellsPerSide = 32;

    // One bit per cell, one uint per cell row (CellsPerSide == 32).
    readonly uint[] _rows = new uint[CellsPerSide];
    int _cell;
    int _usedCells;

    public ShadowAtlasPacker(int atlasSize) => Reset(atlasSize);

    public int AtlasSize { get; private set; }

    /// <summary>Smallest tile edge in texels.</summary>
    public int MinTileSize => _cell;

    public long UsedArea => (long)_usedCells * _cell * _cell;
    public long FreeArea => (long)AtlasSize * AtlasSize - UsedArea;

    /// <summary>Free everything and switch to <paramref name="atlasSize"/> (power of two, at least <see cref="CellsPerSide"/>).</summary>
    public void Reset(int atlasSize)
    {
        if (atlasSize < CellsPerSide || !IsPowerOfTwo(atlasSize))
            throw new ArgumentOutOfRangeException(nameof(atlasSize), atlasSize, "Atlas size must be a power of two >= 32.");
        AtlasSize = atlasSize;
        _cell = atlasSize / CellsPerSide;
        Clear();
    }

    public void Clear()
    {
        Array.Clear(_rows);
        _usedCells = 0;
    }

    public bool IsValidTileSize(int size) => size >= _cell && size <= AtlasSize && IsPowerOfTwo(size);

    /// <summary>Place a <paramref name="size"/>² tile at the first free aligned spot in Morton order.</summary>
    public bool TryAllocate(int size, out ShadowAtlasRect rect)
    {
        rect = default;
        if (!IsValidTileSize(size)) return false;
        int n = size / _cell;
        int blocks = CellsPerSide / n;
        int count = blocks * blocks;
        for (int i = 0; i < count; i++)
        {
            int cx = CompactBits(i) * n;
            int cy = CompactBits(i >> 1) * n;
            if (!CellsFree(cx, cy, n)) continue;
            MarkCells(cx, cy, n, used: true);
            rect = new ShadowAtlasRect(cx * _cell, cy * _cell, size);
            return true;
        }
        return false;
    }

    /// <summary>Claim exactly <paramref name="rect"/> (e.g. a cached tile). Fails when misaligned, outside or overlapping.</summary>
    public bool TryReserve(in ShadowAtlasRect rect)
    {
        if (!IsAligned(rect)) return false;
        int n = rect.Size / _cell;
        int cx = rect.X / _cell, cy = rect.Y / _cell;
        if (!CellsFree(cx, cy, n)) return false;
        MarkCells(cx, cy, n, used: true);
        return true;
    }

    /// <summary>Release a tile returned by <see cref="TryAllocate"/> or <see cref="TryReserve"/>.</summary>
    public void Free(in ShadowAtlasRect rect)
    {
        if (!IsAligned(rect)) return;
        int n = rect.Size / _cell;
        MarkCells(rect.X / _cell, rect.Y / _cell, n, used: false);
    }

    bool IsAligned(in ShadowAtlasRect r)
        => IsValidTileSize(r.Size) && r.X >= 0 && r.Y >= 0 && r.X % r.Size == 0 && r.Y % r.Size == 0
           && r.X + r.Size <= AtlasSize && r.Y + r.Size <= AtlasSize;

    static uint RowMask(int cx, int n) => n >= 32 ? uint.MaxValue : ((1u << n) - 1u) << cx;

    bool CellsFree(int cx, int cy, int n)
    {
        uint mask = RowMask(cx, n);
        for (int r = cy; r < cy + n; r++)
            if ((_rows[r] & mask) != 0) return false;
        return true;
    }

    void MarkCells(int cx, int cy, int n, bool used)
    {
        uint mask = RowMask(cx, n);
        for (int r = cy; r < cy + n; r++)
        {
            int before = SN.BitOperations.PopCount(_rows[r] & mask);
            if (used) _rows[r] |= mask;
            else _rows[r] &= ~mask;
            int after = SN.BitOperations.PopCount(_rows[r] & mask);
            _usedCells += after - before;
        }
    }

    /// <summary>Even bits of <paramref name="v"/> packed together (Morton decode).</summary>
    static int CompactBits(int v)
    {
        v &= 0x55555555;
        v = (v | (v >> 1)) & 0x33333333;
        v = (v | (v >> 2)) & 0x0F0F0F0F;
        v = (v | (v >> 4)) & 0x00FF00FF;
        v = (v | (v >> 8)) & 0x0000FFFF;
        return v;
    }

    public static bool IsPowerOfTwo(int v) => v > 0 && (v & (v - 1)) == 0;

    /// <summary>Largest power of two &lt;= <paramref name="v"/> (0 for v &lt;= 0).</summary>
    public static int FloorPowerOfTwo(int v) => v <= 0 ? 0 : 1 << (31 - SN.BitOperations.LeadingZeroCount((uint)v));
}
