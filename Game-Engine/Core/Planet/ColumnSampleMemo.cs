#nullable enable
using System;
using System.Runtime.CompilerServices;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Per-thread direct-mapped memo for column (sphere direction) samples.
/// A mesh job asks the same question about one vertex many times over (shell
/// splat, shore sand, water sheet, river carve) and once more for the water
/// patch on the same grid. The answer depends only on the direction, one aux
/// float and the owner object, so it is kept and reused. Keys match exactly
/// (bitwise), so neighbouring vertices never share an answer.
/// </summary>
internal sealed class ColumnSampleMemo<T>
{
    readonly int _mask;
    readonly SN.Vector3[] _dir;
    readonly float[] _aux;
    readonly object?[] _owner;
    readonly long[] _tag;
    readonly bool[] _valid;
    readonly T[] _value;

    public ColumnSampleMemo(int capacityPow2)
    {
        int cap = 1;
        while (cap < capacityPow2)
            cap <<= 1;
        _mask = cap - 1;
        _dir = new SN.Vector3[cap];
        _aux = new float[cap];
        _owner = new object?[cap];
        _tag = new long[cap];
        _valid = new bool[cap];
        _value = new T[cap];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Hash(in SN.Vector3 dir, float aux)
    {
        unchecked
        {
            int h = BitConverter.SingleToInt32Bits(dir.X) * unchecked((int)0x9E3779B1u);
            h ^= BitConverter.SingleToInt32Bits(dir.Y) * unchecked((int)0x85EBCA77u);
            h ^= BitConverter.SingleToInt32Bits(dir.Z) * unchecked((int)0xC2B2AE3Du);
            h ^= BitConverter.SingleToInt32Bits(aux) * 0x27D4EB2F;
            h ^= h >> 15;
            h *= 0x2C1B3C6D;
            h ^= h >> 12;
            return h;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet(object? owner, long tag, in SN.Vector3 dir, float aux, out T value)
    {
        int i = Hash(dir, aux) & _mask;
        if (_valid[i] && _tag[i] == tag && _aux[i] == aux && _dir[i] == dir && ReferenceEquals(_owner[i], owner))
        {
            value = _value[i];
            return true;
        }
        value = default!;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(object? owner, long tag, in SN.Vector3 dir, float aux, T value)
    {
        int i = Hash(dir, aux) & _mask;
        _dir[i] = dir;
        _aux[i] = aux;
        _owner[i] = owner;
        _tag[i] = tag;
        _value[i] = value;
        _valid[i] = true;
    }
}

/// <summary>
/// Hit/miss counters for the column memos, summed over all threads. Diagnostic;
/// <see cref="PlanetMeshGenerator.TakePhaseSummary"/> reads and resets them.
/// </summary>
public static class ColumnSampleStats
{
    public static long BiomeCalls, BiomeEvals;
    public static long NodeMaskCalls, NodeMaskEvals;
    public static long WaterCalls, WaterEvals;
    public static long CarveCalls, CarveEvals;

    public static string Take()
    {
        long bc = System.Threading.Interlocked.Exchange(ref BiomeCalls, 0);
        long be = System.Threading.Interlocked.Exchange(ref BiomeEvals, 0);
        long nc = System.Threading.Interlocked.Exchange(ref NodeMaskCalls, 0);
        long ne = System.Threading.Interlocked.Exchange(ref NodeMaskEvals, 0);
        long wc = System.Threading.Interlocked.Exchange(ref WaterCalls, 0);
        long we = System.Threading.Interlocked.Exchange(ref WaterEvals, 0);
        long cc = System.Threading.Interlocked.Exchange(ref CarveCalls, 0);
        long ce = System.Threading.Interlocked.Exchange(ref CarveEvals, 0);
        return $"biomes={be}/{bc} nodeMask={ne}/{nc} water={we}/{wc} carve={ce}/{cc}";
    }
}
