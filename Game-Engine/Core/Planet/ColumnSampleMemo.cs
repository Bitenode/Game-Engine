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
/// Each thread counts on its own, because these are raised dozens of times for one terrain height.
/// </summary>
public static class ColumnSampleStats
{
    public sealed class Counters
    {
        // Keeps two threads' counters off one cache line.
#pragma warning disable CS0169, CS0649
        readonly Padding _before;
        public long BiomeCalls, BiomeEvals;
        public long NodeMaskCalls, NodeMaskEvals;
        public long WaterCalls, WaterEvals;
        public long CarveCalls, CarveEvals;
        readonly Padding _after;
#pragma warning restore CS0169, CS0649
        internal readonly System.Threading.Thread Owner = System.Threading.Thread.CurrentThread;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 128)]
    struct Padding { }

    [ThreadStatic] static Counters? t_mine;
    static readonly System.Collections.Generic.List<Counters> s_all = new();
    static readonly long[] s_retired = new long[8];
    static readonly long[] s_taken = new long[8];

    /// <summary>The calling thread's counters.</summary>
    public static Counters Mine => t_mine ?? Register();

    static Counters Register()
    {
        var c = new Counters();
        lock (s_all)
            s_all.Add(c);
        return t_mine = c;
    }

    static void AddTo(Span<long> sum, Counters c)
    {
        sum[0] += c.BiomeCalls; sum[1] += c.BiomeEvals;
        sum[2] += c.NodeMaskCalls; sum[3] += c.NodeMaskEvals;
        sum[4] += c.WaterCalls; sum[5] += c.WaterEvals;
        sum[6] += c.CarveCalls; sum[7] += c.CarveEvals;
    }

    public static string Take()
    {
        Span<long> n = stackalloc long[8];
        lock (s_all)
        {
            for (int i = s_all.Count - 1; i >= 0; i--)
            {
                if (s_all[i].Owner.IsAlive)
                {
                    AddTo(n, s_all[i]);
                    continue;
                }
                AddTo(s_retired, s_all[i]);
                s_all.RemoveAt(i);
            }
            for (int i = 0; i < n.Length; i++)
            {
                long total = n[i] + s_retired[i];
                n[i] = total - s_taken[i];
                s_taken[i] = total;
            }
        }
        return $"biomes={n[1]}/{n[0]} nodeMask={n[3]}/{n[2]} water={n[5]}/{n[4]} carve={n[7]}/{n[6]}";
    }
}
