#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Spatial BVH over static scene renderables for fast frustum culling.
/// Conservative AABB-vs-6-plane culling guarantees the exact same visible set as linear per-object
/// frustum tests, falls back to linear scan below <see cref="BvhThreshold"/> items, and supports
/// O(N) in-place shifting on <see cref="FloatingOrigin.OriginRebased"/> without rebuilding.
/// </summary>
public sealed class StaticRenderBvh
{
    public const int BvhThreshold = 64;
    const int LeafCapacity = 8;

    public struct Entry
    {
        public int PayloadIndex;
        public SN.Vector3 Min;
        public SN.Vector3 Max;
        public SN.Vector3 Center;
    }

    struct Node
    {
        public SN.Vector3 Min;
        public SN.Vector3 Max;
        public int LeftOrFirst;
        public int Right;
        public int Count; // > 0 means leaf
    }

    readonly List<Entry> _entries = new(128);
    readonly List<Node> _nodes = new(256);
    int[] _stack = new int[128];
    bool _built;
    const int MaxDepth = 24;

    public int EntryCount => _entries.Count;
    public int NodeCount => _nodes.Count;
    public bool UsesBvh => _built && _entries.Count >= BvhThreshold && _nodes.Count > 0;

    public void Clear()
    {
        _entries.Clear();
        _nodes.Clear();
        _built = false;
    }

    public void Add(int payloadIndex, SN.Vector3 min, SN.Vector3 max)
    {
        _entries.Add(new Entry
        {
            PayloadIndex = payloadIndex,
            Min = min,
            Max = max,
            Center = (min + max) * 0.5f
        });
        _built = false;
    }

    public void Build()
    {
        _nodes.Clear();
        if (_entries.Count == 0)
        {
            _built = true;
            return;
        }
        if (_entries.Count < BvhThreshold)
        {
            _built = true;
            return;
        }
        BuildNode(0, _entries.Count, 0);
        _built = true;
    }

    /// <summary>Shift all cached bounds in-place when <see cref="FloatingOrigin"/> rebases the world.</summary>
    public void ShiftOrigin(SN.Vector3 delta)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            e.Min += delta;
            e.Max += delta;
            e.Center += delta;
            _entries[i] = e;
        }
        for (int i = 0; i < _nodes.Count; i++)
        {
            var n = _nodes[i];
            n.Min += delta;
            n.Max += delta;
            _nodes[i] = n;
        }
    }

    /// <summary>
    /// Collect every payload index whose AABB intersects or lies inside the 6 frustum planes
    /// (<c>Ax + By + Cz + D &gt;= 0</c> is inside).
    /// </summary>
    public void QueryFrustum(ReadOnlySpan<SN.Vector4> frustumPlanes, List<int> outPayloads)
    {
        outPayloads.Clear();
        if (_entries.Count == 0) return;

        if (!UsesBvh)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (AabbIntersectsFrustum(e.Min, e.Max, frustumPlanes))
                    outPayloads.Add(e.PayloadIndex);
            }
            return;
        }

        int sp = 0;
        _stack[sp++] = 0;
        while (sp > 0)
        {
            var node = _nodes[_stack[--sp]];
            if (!AabbIntersectsFrustum(node.Min, node.Max, frustumPlanes))
                continue;

            if (node.Count > 0)
            {
                int end = node.LeftOrFirst + node.Count;
                for (int i = node.LeftOrFirst; i < end; i++)
                {
                    var e = _entries[i];
                    if (AabbIntersectsFrustum(e.Min, e.Max, frustumPlanes))
                        outPayloads.Add(e.PayloadIndex);
                }
            }
            else
            {
                if (sp + 2 > _stack.Length)
                    Array.Resize(ref _stack, _stack.Length * 2);
                _stack[sp++] = node.LeftOrFirst;
                _stack[sp++] = node.Right;
            }
        }
        // Preserve exact linear scene-graph order so draw/transparency sorting matches linear walk.
        if (outPayloads.Count > 1)
            outPayloads.Sort();
    }

    int BuildNode(int start, int count, int depth)
    {
        int nodeIdx = _nodes.Count;
        _nodes.Add(default);

        SN.Vector3 min = _entries[start].Min;
        SN.Vector3 max = _entries[start].Max;
        SN.Vector3 cMin = _entries[start].Center;
        SN.Vector3 cMax = _entries[start].Center;

        int end = start + count;
        for (int i = start + 1; i < end; i++)
        {
            var e = _entries[i];
            min = SN.Vector3.Min(min, e.Min);
            max = SN.Vector3.Max(max, e.Max);
            cMin = SN.Vector3.Min(cMin, e.Center);
            cMax = SN.Vector3.Max(cMax, e.Center);
        }

        if (count <= LeafCapacity || depth >= MaxDepth)
        {
            _nodes[nodeIdx] = new Node { Min = min, Max = max, LeftOrFirst = start, Right = -1, Count = count };
            return nodeIdx;
        }

        var extent = cMax - cMin;
        int axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : (extent.Y >= extent.Z ? 1 : 2);
        float split = axis == 0 ? (cMin.X + cMax.X) * 0.5f
                    : axis == 1 ? (cMin.Y + cMax.Y) * 0.5f
                    : (cMin.Z + cMax.Z) * 0.5f;

        int mid = Partition(start, end, axis, split);
        // Guard against degenerate unbalanced splits that could build an O(N)-deep tree.
        int minSide = Math.Max(1, count >> 3);
        if (mid - start < minSide || end - mid < minSide)
            mid = start + (count >> 1);

        int left = BuildNode(start, mid - start, depth + 1);
        int right = BuildNode(mid, end - mid, depth + 1);
        _nodes[nodeIdx] = new Node { Min = min, Max = max, LeftOrFirst = left, Right = right, Count = 0 };
        return nodeIdx;
    }

    int Partition(int start, int end, int axis, float split)
    {
        int i = start;
        int j = end - 1;
        while (i <= j)
        {
            float c = axis == 0 ? _entries[i].Center.X : (axis == 1 ? _entries[i].Center.Y : _entries[i].Center.Z);
            if (c < split)
            {
                i++;
            }
            else
            {
                (_entries[i], _entries[j]) = (_entries[j], _entries[i]);
                j--;
            }
        }
        return i;
    }

    /// <summary>Conservative positive-vertex AABB vs 6-plane frustum test.</summary>
    public static bool AabbIntersectsFrustum(SN.Vector3 min, SN.Vector3 max, ReadOnlySpan<SN.Vector4> planes)
    {
        for (int i = 0; i < planes.Length; i++)
        {
            var p = planes[i];
            float px = p.X >= 0f ? max.X : min.X;
            float py = p.Y >= 0f ? max.Y : min.Y;
            float pz = p.Z >= 0f ? max.Z : min.Z;
            if (p.X * px + p.Y * py + p.Z * pz + p.W < 0f)
                return false;
        }
        return true;
    }

    /// <summary>Compute conservative world AABB from a mesh local bounding sphere and world matrix.</summary>
    public static void SphereToWorldAabb(SN.Vector3 localCenter, float localRadius, in SN.Matrix4x4 world, out SN.Vector3 min, out SN.Vector3 max)
    {
        var wc = SN.Vector3.Transform(localCenter, world);
        float sx = new SN.Vector3(world.M11, world.M12, world.M13).Length();
        float sy = new SN.Vector3(world.M21, world.M22, world.M23).Length();
        float sz = new SN.Vector3(world.M31, world.M32, world.M33).Length();
        float wr = localRadius * MathF.Max(sx, MathF.Max(sy, sz));
        var r = new SN.Vector3(wr, wr, wr);
        min = wc - r;
        max = wc + r;
    }
}
