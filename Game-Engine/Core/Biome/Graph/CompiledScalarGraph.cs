#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Noise;
using SN = System.Numerics;

namespace Game_Engine.Core.Biome.Graph;

internal enum ScalarOpCode : byte
{
    Const = 0,
    CoordLat,
    CoordLon,
    CoordAlt,
    SimplexNoise,
    CellularNoise,
    Temperature,
    Moisture,
    Height,
    Altitude,
    Blend,
    Math,
    Mask,
    Remap,
    Curve,
    Clamp,
    Invert,
    Smoothstep,
    HeightBand,
    SlopeCurvature,
    GraphMerge,
    Erosion,
    Slope,
    Cave,
    Continent,
    DomainWarp,
    LatitudeBand,
    RainShadow,
    Climate,
    Select,
    MountainRange,
    Canyon,
    Plateau,
    Terrace,
    Archipelago,
    SandDunes,
    Glacier,
    TectonicPlates,
    ValueNoise,
    PerlinNoise,
    WhiteNoise,
    PeriodicNoise,
    CurlNoise,
}

internal readonly struct ScalarOp
{
    public readonly ScalarOpCode Code;
    public readonly int In0;
    public readonly int In1;
    public readonly int In2;
    public readonly int In3;
    public readonly int In4;
    public readonly int AuxInt0;
    public readonly int AuxInt1;
    public readonly float P0;
    public readonly float P1;
    public readonly float P2;
    public readonly float P3;
    public readonly float P4;

    public ScalarOp(
        ScalarOpCode code,
        int in0 = -1,
        int in1 = -1,
        int in2 = -1,
        int in3 = -1,
        int in4 = -1,
        int auxInt0 = 0,
        int auxInt1 = 0,
        float p0 = 0f,
        float p1 = 0f,
        float p2 = 0f,
        float p3 = 0f,
        float p4 = 0f)
    {
        Code = code;
        In0 = in0;
        In1 = in1;
        In2 = in2;
        In3 = in3;
        In4 = in4;
        AuxInt0 = auxInt0;
        AuxInt1 = auxInt1;
        P0 = p0;
        P1 = p1;
        P2 = p2;
        P3 = p3;
        P4 = p4;
    }
}

/// <summary>
/// Immutable, thread-safe, zero-allocation-per-sample compiled representation of float/math/noise/mask
/// subgraphs from a <see cref="BiomeGraph"/>. Safe to evaluate concurrently on chunk-meshing worker threads.
/// </summary>
public sealed class CompiledScalarGraph
{
    readonly ScalarOp[] _ops;
    readonly SimplexNoise[] _simplexNoises;
    readonly CellularNoise[] _cellularNoises;
    readonly ValueNoise[] _valueNoises;
    readonly PerlinNoise[] _perlinNoises;
    readonly WhiteNoise[] _whiteNoises;
    readonly PeriodicNoise[] _periodicNoises;
    readonly CurlNoise[] _curlNoises;
    readonly ulong _structureHash;

    [ThreadStatic] static float[]? t_scratch;

    public int OpCount => _ops.Length;
    public ulong StructureHash => _structureHash;

    internal CompiledScalarGraph(
        ScalarOp[] ops,
        SimplexNoise[] simplexNoises,
        CellularNoise[] cellularNoises,
        ValueNoise[]? valueNoises = null,
        PerlinNoise[]? perlinNoises = null,
        WhiteNoise[]? whiteNoises = null,
        PeriodicNoise[]? periodicNoises = null,
        CurlNoise[]? curlNoises = null)
    {
        _ops = ops;
        _simplexNoises = simplexNoises;
        _cellularNoises = cellularNoises;
        _valueNoises = valueNoises ?? Array.Empty<ValueNoise>();
        _perlinNoises = perlinNoises ?? Array.Empty<PerlinNoise>();
        _whiteNoises = whiteNoises ?? Array.Empty<WhiteNoise>();
        _periodicNoises = periodicNoises ?? Array.Empty<PeriodicNoise>();
        _curlNoises = curlNoises ?? Array.Empty<CurlNoise>();
        _structureHash = ComputeHash(ops);
    }

    /// <summary>
    /// Evaluate a compiled output slot at the given sample context.
    /// Zero heap allocations per call.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Evaluate(int slot, in BiomeEvalContext ctx)
    {
        if (slot < 0 || slot >= _ops.Length)
            return 0f;
        return EvaluateInternal(slot, in ctx, depth: 0);
    }

    /// <summary>
    /// Evaluate several output slots at one sample context in a single pass.
    /// <see cref="Evaluate"/> runs every op up to the requested slot, so asking
    /// for N masks one by one costs N graph walks; this walks the program once
    /// up to the highest slot and reads all of them out. Invalid slots read 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void EvaluateSlots(ReadOnlySpan<int> slots, in BiomeEvalContext ctx, Span<float> results)
        => EvaluateSlots(slots, null, in ctx, results);

    /// <param name="needed">From <see cref="FindNeededOps"/>: ops no requested slot reads are skipped. Null runs them all.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void EvaluateSlots(ReadOnlySpan<int> slots, bool[]? needed, in BiomeEvalContext ctx, Span<float> results)
    {
        int maxSlot = -1;
        for (int i = 0; i < slots.Length; i++)
            if (slots[i] > maxSlot && slots[i] < _ops.Length)
                maxSlot = slots[i];
        if (maxSlot < 0)
        {
            results.Slice(0, slots.Length).Clear();
            return;
        }

        int count = maxSlot + 1;
        if (count <= 128)
        {
            Span<float> regs = stackalloc float[count];
            ExecuteRange(regs, count, in ctx, 0, needed);
            ReadSlots(regs, slots, results);
            return;
        }

        var arr = t_scratch;
        if (arr == null || arr.Length < count)
            t_scratch = arr = new float[Math.Max(256, count)];
        var span = arr.AsSpan(0, count);
        ExecuteRange(span, count, in ctx, 0, needed);
        ReadSlots(span, slots, results);
    }

    /// <summary>Marks every op the given slots read, directly or through other ops.</summary>
    public bool[] FindNeededOps(ReadOnlySpan<int> slots)
    {
        var needed = new bool[_ops.Length];
        foreach (int s in slots)
            if (s >= 0 && s < needed.Length)
                needed[s] = true;
        // An op only reads slots emitted before it.
        for (int i = _ops.Length - 1; i >= 0; i--)
        {
            if (!needed[i]) continue;
            ref readonly var op = ref _ops[i];
            if (op.In0 >= 0) needed[op.In0] = true;
            if (op.In1 >= 0) needed[op.In1] = true;
            if (op.In2 >= 0) needed[op.In2] = true;
            if (op.In3 >= 0) needed[op.In3] = true;
            if (op.In4 >= 0) needed[op.In4] = true;
        }
        return needed;
    }

    /// <summary>False when the slot reads the same at every altitude, so one evaluation per direction is enough.</summary>
    public bool DependsOnAltitude(int slot)
    {
        if (slot < 0 || slot >= _ops.Length)
            return false;
        var needed = FindNeededOps(stackalloc int[] { slot });
        for (int i = 0; i <= slot; i++)
        {
            if (!needed[i]) continue;
            ref readonly var op = ref _ops[i];
            bool reads = op.Code switch
            {
                ScalarOpCode.CoordAlt => true,
                ScalarOpCode.Altitude or ScalarOpCode.HeightBand or ScalarOpCode.Terrace => op.In0 < 0,
                ScalarOpCode.Climate or ScalarOpCode.Select => op.In2 < 0,
                _ => false,
            };
            if (reads)
                return true;
        }
        return false;
    }

    static void ReadSlots(ReadOnlySpan<float> regs, ReadOnlySpan<int> slots, Span<float> results)
    {
        for (int i = 0; i < slots.Length; i++)
        {
            int s = slots[i];
            results[i] = s >= 0 && s < regs.Length ? regs[s] : 0f;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    float EvaluateInternal(int targetSlot, in BiomeEvalContext ctx, int depth)
    {
        int count = targetSlot + 1;
        if (count <= 128 && depth == 0)
        {
            Span<float> regs = stackalloc float[count];
            ExecuteRange(regs, count, in ctx, depth);
            return regs[targetSlot];
        }

        if (count <= 64)
        {
            Span<float> regs = stackalloc float[count];
            ExecuteRange(regs, count, in ctx, depth);
            return regs[targetSlot];
        }

        // Fallback for very large graphs (>128 ops): per-thread scratch only at depth 0,
        // or chunked slice for recursive depth > 0.
        int offset = depth * count;
        int needed = offset + count;
        var arr = t_scratch;
        if (arr == null || arr.Length < needed)
            t_scratch = arr = new float[Math.Max(256, needed)];
        var span = arr.AsSpan(offset, count);
        ExecuteRange(span, count, in ctx, depth);
        return span[targetSlot];
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    void ExecuteRange(Span<float> regs, int count, in BiomeEvalContext ctx, int depth, bool[]? needed = null)
    {
        var ops = _ops;
        for (int i = 0; i < count; i++)
        {
            if (needed != null && !needed[i])
                continue;
            ref readonly var op = ref ops[i];
            float v = 0f;
            switch (op.Code)
            {
                case ScalarOpCode.Const:
                    v = op.P0;
                    break;

                case ScalarOpCode.CoordLat:
                    v = ctx.Latitude;
                    break;

                case ScalarOpCode.CoordLon:
                    v = ctx.Longitude;
                    break;

                case ScalarOpCode.CoordAlt:
                    v = ctx.Altitude;
                    break;

                case ScalarOpCode.SimplexNoise:
                {
                    float freq = MathF.Max(0.00001f, op.In0 >= 0 ? regs[op.In0] : op.P0);
                    int octaves = Math.Clamp((int)(op.In1 >= 0 ? regs[op.In1] : op.P1), 1, 12);
                    var noise = _simplexNoises[op.AuxInt0];
                    int mode = op.AuxInt1;
                    float x = ctx.SphereX * freq * 1000f;
                    float y = ctx.SphereY * freq * 1000f;
                    float z = ctx.SphereZ * freq * 1000f;
                    float amp = 1f, sum = 0f, norm = 0f;
                    for (int o = 0; o < octaves; o++)
                    {
                        float n = noise.Noise3D(x, y, z);
                        if (mode == 1) n = 1f - MathF.Abs(n);
                        else if (mode == 2) n = MathF.Abs(n);
                        sum += n * amp;
                        norm += amp;
                        amp *= 0.5f;
                        x *= 2f; y *= 2f; z *= 2f;
                    }
                    v = norm > 1e-6f ? sum / norm : 0f;
                    break;
                }

                case ScalarOpCode.CellularNoise:
                {
                    float freq = MathF.Max(0.00001f, op.In0 >= 0 ? regs[op.In0] : op.P0);
                    float jitter = Math.Clamp(op.In1 >= 0 ? regs[op.In1] : op.P1, 0f, 1f);
                    var cell = _cellularNoises[op.AuxInt0];
                    var distMode = (CellularDistanceMode)(op.AuxInt1 & 0xF);
                    int outKind = (op.AuxInt1 >> 4) & 0xF;
                    float scale = freq * 1000f;
                    var (f1, f2, hash) = cell.Sample3D(
                        ctx.SphereX * scale, ctx.SphereY * scale, ctx.SphereZ * scale,
                        jitter, distMode);
                    v = outKind switch
                    {
                        1 => MathF.Max(0f, f2 - f1),
                        2 => CellularNoise.HashToUnitFloat(hash),
                        _ => f1,
                    };
                    break;
                }

                case ScalarOpCode.ValueNoise:
                {
                    float freq = MathF.Max(0.00001f, op.In0 >= 0 ? regs[op.In0] : op.P0);
                    int octaves = Math.Clamp((int)(op.In1 >= 0 ? regs[op.In1] : op.P1), 1, 12);
                    var noise = _valueNoises[op.AuxInt0];
                    v = BiomeNoiseSampling.FbmValue(
                        noise,
                        BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                        octaves);
                    break;
                }

                case ScalarOpCode.PerlinNoise:
                {
                    float freq = MathF.Max(0.00001f, op.In0 >= 0 ? regs[op.In0] : op.P0);
                    int octaves = Math.Clamp((int)(op.In1 >= 0 ? regs[op.In1] : op.P1), 1, 12);
                    var noise = _perlinNoises[op.AuxInt0];
                    v = BiomeNoiseSampling.FbmPerlin(
                        noise,
                        BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                        octaves);
                    break;
                }

                case ScalarOpCode.WhiteNoise:
                {
                    float freq = MathF.Max(0.00001f, op.In0 >= 0 ? regs[op.In0] : op.P0);
                    var noise = _whiteNoises[op.AuxInt0];
                    v = BiomeNoiseSampling.White(
                        noise,
                        BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                        op.AuxInt1 == 1);
                    break;
                }

                case ScalarOpCode.PeriodicNoise:
                {
                    float freq = MathF.Max(0.00001f, op.In0 >= 0 ? regs[op.In0] : op.P0);
                    int period = Math.Clamp((int)(op.In1 >= 0 ? regs[op.In1] : op.P1), 1, 256);
                    var noise = _periodicNoises[op.AuxInt0];
                    v = BiomeNoiseSampling.Periodic(
                        noise,
                        BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                        period);
                    break;
                }

                case ScalarOpCode.CurlNoise:
                {
                    float freq = MathF.Max(0.00001f, op.In0 >= 0 ? regs[op.In0] : op.P0);
                    var noise = _curlNoises[op.AuxInt0];
                    v = BiomeNoiseSampling.Curl(
                        noise,
                        BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                        BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                        op.AuxInt1);
                    break;
                }

                case ScalarOpCode.Temperature:
                {
                    float latW = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float noiseW = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    float lat = 1f - MathF.Abs(ctx.Latitude);
                    float n = _simplexNoises[op.AuxInt0].Noise3D(ctx.SphereX * 2f, ctx.SphereY * 2f, ctx.SphereZ * 2f) * 0.5f + 0.5f;
                    v = Math.Clamp(lat * latW * (1f - noiseW) + n * noiseW, 0f, 1f);
                    break;
                }

                case ScalarOpCode.Moisture:
                {
                    float scale = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float n = _simplexNoises[op.AuxInt0].Noise3D(ctx.SphereX * scale, ctx.SphereY * scale, ctx.SphereZ * scale);
                    v = Math.Clamp(n * 0.5f + 0.5f, 0f, 1f);
                    break;
                }

                case ScalarOpCode.Height:
                {
                    float n = op.In0 >= 0 ? regs[op.In0] : 0f;
                    float baseH = op.In1 >= 0 ? regs[op.In1] : op.P0;
                    float amp = op.In2 >= 0 ? regs[op.In2] : op.P1;
                    v = baseH + n * amp;
                    break;
                }

                case ScalarOpCode.Altitude:
                {
                    float raw = op.In0 >= 0 ? regs[op.In0] : ctx.Altitude;
                    float sea = op.In1 >= 0 ? regs[op.In1] : op.P0;
                    float maxH = MathF.Max(1e-4f, op.In2 >= 0 ? regs[op.In2] : op.P1);
                    v = Math.Clamp((raw - sea) / maxH, 0f, 1f);
                    break;
                }

                case ScalarOpCode.Blend:
                {
                    float a = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float b = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    float w = Math.Clamp(op.In2 >= 0 ? regs[op.In2] : op.P2, 0f, 1f);
                    v = a + (b - a) * w;
                    break;
                }

                case ScalarOpCode.Math:
                {
                    float a = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float b = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    v = (BiomeMathOp)op.AuxInt0 switch
                    {
                        BiomeMathOp.Add => a + b,
                        BiomeMathOp.Subtract => a - b,
                        BiomeMathOp.Multiply => a * b,
                        BiomeMathOp.Divide => MathF.Abs(b) < 1e-8f ? 0f : a / b,
                        BiomeMathOp.Clamp => Math.Clamp(a, 0f, b > 0f ? b : 1f),
                        BiomeMathOp.Smoothstep => Smoothstep(0f, b > 0f ? b : 1f, a),
                        BiomeMathOp.Remap => Remap(a, 0f, 1f, 0f, b, clamp: false),
                        BiomeMathOp.Min => MathF.Min(a, b),
                        BiomeMathOp.Max => MathF.Max(a, b),
                        _ => a + b,
                    };
                    break;
                }

                case ScalarOpCode.Mask:
                {
                    float a = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float b = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    v = (BiomeMaskBlendMode)op.AuxInt0 switch
                    {
                        BiomeMaskBlendMode.Add => Math.Clamp(a + b, 0f, 1f),
                        BiomeMaskBlendMode.Multiply => a * b,
                        BiomeMaskBlendMode.Screen => 1f - (1f - a) * (1f - b),
                        BiomeMaskBlendMode.Overlay => a < 0.5f ? 2f * a * b : 1f - 2f * (1f - a) * (1f - b),
                        BiomeMaskBlendMode.Subtract => Math.Clamp(a - b, 0f, 1f),
                        _ => a * b,
                    };
                    break;
                }

                case ScalarOpCode.Remap:
                {
                    float x = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float inMin = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    float inMax = op.In2 >= 0 ? regs[op.In2] : op.P2;
                    float outMin = op.In3 >= 0 ? regs[op.In3] : op.P3;
                    float outMax = op.In4 >= 0 ? regs[op.In4] : op.P4;
                    v = Remap(x, inMin, inMax, outMin, outMax, clamp: op.AuxInt0 != 0);
                    break;
                }

                case ScalarOpCode.Curve:
                {
                    float x = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    v = EvalCurve(x, op.AuxInt0, op.P1);
                    break;
                }

                case ScalarOpCode.Clamp:
                {
                    float x = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float lo = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    float hi = op.In2 >= 0 ? regs[op.In2] : op.P2;
                    if (hi < lo) (lo, hi) = (hi, lo);
                    v = Math.Clamp(x, lo, hi);
                    break;
                }

                case ScalarOpCode.Invert:
                {
                    float x = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    v = op.AuxInt0 != 0 ? -x : (1f - x);
                    break;
                }

                case ScalarOpCode.Smoothstep:
                {
                    float x = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float e0 = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    float e1 = op.In2 >= 0 ? regs[op.In2] : op.P2;
                    v = Smoothstep(e0, e1, x);
                    break;
                }

                case ScalarOpCode.HeightBand:
                {
                    float alt = op.In0 >= 0 ? regs[op.In0] : ctx.Altitude;
                    v = EvalHeightBand(alt, op.P0, op.P1, op.P2);
                    break;
                }

                case ScalarOpCode.SlopeCurvature:
                {
                    int heightSlot = op.In0;
                    if (heightSlot < 0 || depth >= 2)
                    {
                        v = 0f;
                    }
                    else
                    {
                        float hC = regs[heightSlot];
                        float eps = Math.Clamp(op.P0, 0.0005f, 0.25f);
                        var dir = new SN.Vector3(ctx.SphereX, ctx.SphereY, ctx.SphereZ);
                        float lenSq = dir.LengthSquared();
                        dir = lenSq > 1e-12f ? dir / MathF.Sqrt(lenSq) : SN.Vector3.UnitX;
                        var refUp = MathF.Abs(dir.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
                        var t0 = SN.Vector3.Normalize(SN.Vector3.Cross(refUp, dir));
                        var t1 = SN.Vector3.Cross(dir, t0);

                        float hPx = EvalAtDir(heightSlot, SN.Vector3.Normalize(dir + t0 * eps), in ctx, depth + 1);
                        float hNx = EvalAtDir(heightSlot, SN.Vector3.Normalize(dir - t0 * eps), in ctx, depth + 1);
                        float hPy = EvalAtDir(heightSlot, SN.Vector3.Normalize(dir + t1 * eps), in ctx, depth + 1);
                        float hNy = EvalAtDir(heightSlot, SN.Vector3.Normalize(dir - t1 * eps), in ctx, depth + 1);

                        float inv2Eps = 1f / (2f * eps);
                        float gx = (hPx - hNx) * inv2Eps;
                        float gy = (hPy - hNy) * inv2Eps;
                        float grad = MathF.Sqrt(gx * gx + gy * gy);
                        // Approximate Laplacian: positive at peaks (convex), negative in valleys (concave).
                        float lap = (4f * hC - (hPx + hNx + hPy + hNy)) / MathF.Max(1e-6f, eps * eps);

                        v = op.AuxInt0 switch
                        {
                            1 => Math.Clamp(MathF.Max(0f, lap) * 0.001f * op.P2, 0f, 1f),
                            2 => Math.Clamp(MathF.Max(0f, -lap) * 0.001f * op.P2, 0f, 1f),
                            _ => Math.Clamp(MathF.Atan(grad * 0.02f * op.P1) * (2f / MathF.PI), 0f, 1f),
                        };
                    }
                    break;
                }

                case ScalarOpCode.GraphMerge:
                {
                    int mode = op.AuxInt0; // 0=Add, 1=Average, 2=Max, 3=Min, 4=Multiply
                    int nConn = 0;
                    float acc = mode == 4 ? 1f : (mode == 2 ? float.NegativeInfinity : (mode == 3 ? float.PositiveInfinity : 0f));

                    AccumulateMerge(op.In0, regs, mode, ref acc, ref nConn);
                    AccumulateMerge(op.In1, regs, mode, ref acc, ref nConn);
                    AccumulateMerge(op.In2, regs, mode, ref acc, ref nConn);
                    AccumulateMerge(op.In3, regs, mode, ref acc, ref nConn);

                    if (nConn == 0) v = 0f;
                    else if (mode == 1) v = acc / nConn;
                    else v = acc;
                    break;
                }

                case ScalarOpCode.Erosion:
                {
                    float strength = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float freq = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    float e = _simplexNoises[op.AuxInt0].Noise3D(
                        ctx.SphereX * freq * 1000f, ctx.SphereY * freq * 1000f, ctx.SphereZ * freq * 1000f);
                    v = Math.Clamp((e * 0.5f + 0.5f) * strength, 0f, 1f);
                    break;
                }

                case ScalarOpCode.Slope:
                    v = op.P0 * 0.5f;
                    break;

                case ScalarOpCode.Cave:
                    v = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    break;

                case ScalarOpCode.Continent:
                {
                    float freq = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float thresh = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    float n = _simplexNoises[op.AuxInt0].Noise3D(
                        ctx.SphereX * freq * 1000f, ctx.SphereY * freq * 1000f, ctx.SphereZ * freq * 1000f);
                    v = n * 0.5f + 0.5f >= thresh ? op.P2 : 0f;
                    break;
                }

                case ScalarOpCode.DomainWarp:
                {
                    float val = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float str = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    float w = _simplexNoises[op.AuxInt0].Noise3D(
                        ctx.SphereX * op.P2 * 1000f, ctx.SphereY * op.P2 * 1000f, ctx.SphereZ * op.P2 * 1000f);
                    v = val + w * str;
                    break;
                }

                case ScalarOpCode.LatitudeBand:
                    v = ctx.Latitude >= op.P0 && ctx.Latitude <= op.P1 ? 1f : 0f;
                    break;

                case ScalarOpCode.RainShadow:
                {
                    float moist = op.In0 >= 0 ? regs[op.In0] : op.P0;
                    float str = op.In1 >= 0 ? regs[op.In1] : op.P1;
                    v = Math.Clamp(moist * (1f - str * 0.5f), 0f, 1f);
                    break;
                }

                case ScalarOpCode.Climate:
                {
                    float t = op.In0 >= 0 ? regs[op.In0] : 0.5f;
                    float m = op.In1 >= 0 ? regs[op.In1] : 0.5f;
                    float a = op.In2 >= 0 ? regs[op.In2] : ctx.Altitude;
                    float cooled = t - a * op.P1;
                    v = Math.Clamp(cooled * op.P0 * 0.5f + m * op.P2 * 0.5f, 0f, 1f);
                    break;
                }

                case ScalarOpCode.Select:
                {
                    float t = op.In0 >= 0 ? regs[op.In0] : 0.5f;
                    float m = op.In1 >= 0 ? regs[op.In1] : 0.5f;
                    float a = op.In2 >= 0 ? regs[op.In2] : ctx.Altitude;
                    v = Math.Clamp(t * 0.45f + m * 0.35f + a * 0.2f, 0f, 1f);
                    break;
                }

                case ScalarOpCode.MountainRange:
                {
                    float mask = Math.Clamp(op.In0 >= 0 ? regs[op.In0] : 1f, 0f, 1f);
                    float hAmp = op.In1 >= 0 ? regs[op.In1] : op.P0;
                    var n = _simplexNoises[op.AuxInt0];
                    int ridgeOct = Math.Clamp(op.AuxInt1 & 0xF, 1, 8);
                    int outKind = (op.AuxInt1 >> 4) & 0xF;
                    float freq = MathF.Max(0.0001f, op.P1) * 1000f;
                    float wx = ctx.SphereX * freq;
                    float wy = ctx.SphereY * freq;
                    float wz = ctx.SphereZ * freq;
                    if (op.P3 > 1e-4f)
                    {
                        float ws = op.P3 * 1.5f;
                        wx += n.Noise3D(wx * 0.5f + 5.2f, wy * 0.5f, wz * 0.5f) * ws;
                        wy += n.Noise3D(wx * 0.5f, wy * 0.5f + 9.1f, wz * 0.5f) * ws;
                        wz += n.Noise3D(wx * 0.5f, wy * 0.5f, wz * 0.5f + 3.7f) * ws;
                    }
                    float sum = 0f, amp = 1f, norm = 0f, fMul = 1f;
                    for (int o = 0; o < ridgeOct; o++)
                    {
                        float r = 1f - MathF.Abs(n.Noise3D(wx * fMul, wy * fMul, wz * fMul));
                        sum += r * r * amp;
                        norm += amp;
                        amp *= 0.5f;
                        fMul *= 2.1f;
                    }
                    float ridge = norm > 1e-6f ? Math.Clamp(sum / norm, 0f, 1f) : 0f;
                    ridge = MathF.Pow(ridge, Math.Clamp(op.P2, 0.5f, 6f)) * mask;
                    v = outKind == 1 ? ridge : ridge * hAmp;
                    break;
                }

                case ScalarOpCode.Canyon:
                {
                    float mask = Math.Clamp(op.In0 >= 0 ? regs[op.In0] : 1f, 0f, 1f);
                    float canyonDepth = op.In1 >= 0 ? regs[op.In1] : op.P0;
                    var n = _simplexNoises[op.AuxInt0];
                    int steps = op.AuxInt1 & 0xF;
                    int outKind = (op.AuxInt1 >> 4) & 0xF;
                    float freq = MathF.Max(0.0001f, op.P3) * 1000f;
                    float wx = ctx.SphereX * freq;
                    float wy = ctx.SphereY * freq;
                    float wz = ctx.SphereZ * freq;
                    if (op.P4 > 1e-4f)
                    {
                        float m = op.P4 * 0.8f;
                        wx += n.Noise3D(wx * 0.6f + 13.1f, wy * 0.6f, wz * 0.6f) * m;
                        wy += n.Noise3D(wx * 0.6f, wy * 0.6f + 7.4f, wz * 0.6f) * m;
                        wz += n.Noise3D(wx * 0.6f, wy * 0.6f, wz * 0.6f + 19.3f) * m;
                    }
                    float dist = MathF.Abs(n.Noise3D(wx, wy, wz));
                    float t = 1f - Smoothstep(0f, MathF.Max(0.005f, op.P1), dist);
                    float wall = t > 0f ? MathF.Pow(t, 1f / Math.Clamp(op.P2, 0.5f, 8f)) : 0f;
                    if (steps > 1 && wall > 0.01f && wall < 0.99f)
                    {
                        float st = MathF.Floor(wall * steps) / steps;
                        wall = wall * 0.45f + st * 0.55f;
                    }
                    wall *= mask;
                    v = outKind == 1 ? wall : -wall * canyonDepth;
                    break;
                }

                case ScalarOpCode.Plateau:
                {
                    float mask = Math.Clamp(op.In0 >= 0 ? regs[op.In0] : 1f, 0f, 1f);
                    float hAmp = op.In1 >= 0 ? regs[op.In1] : op.P0;
                    var n = _simplexNoises[op.AuxInt0];
                    int outKind = op.AuxInt1;
                    float freq = MathF.Max(0.0001f, op.P3) * 1000f;
                    float raw = n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq) * 0.5f + 0.5f;
                    float rimHalf = 0.25f / Math.Clamp(op.P2, 0.5f, 12f);
                    float pMask = Smoothstep(op.P4 - rimHalf, op.P4 + rimHalf, raw);
                    float flat = Math.Clamp(op.P1, 0f, 1f);
                    float shaped = pMask * flat + MathF.Pow(pMask, 1.5f) * (1f - flat);
                    shaped *= mask;
                    v = outKind == 1 ? shaped : shaped * hAmp;
                    break;
                }

                case ScalarOpCode.Terrace:
                {
                    float h = op.In0 >= 0 ? regs[op.In0] : ctx.Altitude;
                    float mask = Math.Clamp(op.In1 >= 0 ? regs[op.In1] : 1f, 0f, 1f);
                    int steps = Math.Clamp(op.AuxInt0, 2, 64);
                    float band = EvalHeightBand(h, op.P1, op.P2, 0.05f);
                    float s = h * steps;
                    float fl = MathF.Floor(s);
                    float fr = s - fl;
                    float sharp = Math.Clamp(op.P0, 0f, 0.99f);
                    float rs = sharp * 0.5f;
                    float re = 1f - rs;
                    float qFr = re > rs + 1e-4f ? Smoothstep(rs, re, fr) : (fr >= 0.5f ? 1f : 0f);
                    float quant = (fl + qFr) / steps;
                    float blend = Math.Clamp(op.P3, 0f, 1f) * band * mask;
                    v = h + (quant - h) * blend;
                    break;
                }

                case ScalarOpCode.Archipelago:
                {
                    float mask = Math.Clamp(op.In0 >= 0 ? regs[op.In0] : 1f, 0f, 1f);
                    var n = _simplexNoises[op.AuxInt0];
                    int outKind = op.AuxInt1;
                    float freq = MathF.Max(0.0005f, op.P0) * 1000f;
                    float raw = n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq) * 0.5f + 0.5f;
                    float thresh = 1f - Math.Clamp(op.P1, 0.05f, 0.95f);
                    float isl = Smoothstep(thresh - 0.06f, thresh + 0.14f, raw) * mask;
                    float atoll = Math.Clamp(op.P3, 0f, 1f);
                    float profile = isl;
                    if (atoll > 0.01f && isl > 0.55f)
                    {
                        float center = Smoothstep(0.58f, 0.92f, isl);
                        profile = isl * (1f - center * atoll * 0.65f);
                    }
                    v = outKind == 0 ? isl : profile * op.P2;
                    break;
                }

                case ScalarOpCode.SandDunes:
                {
                    float mask = Math.Clamp(op.In0 >= 0 ? regs[op.In0] : 1f, 0f, 1f);
                    var n = _simplexNoises[op.AuxInt0];
                    float waveFreq = 1f / MathF.Max(0.002f, op.P1);
                    float rad = op.P2 * (MathF.PI / 180f);
                    float phase = (ctx.SphereX * MathF.Cos(rad) + ctx.SphereZ * MathF.Sin(rad)) * waveFreq
                                  + n.Noise3D(ctx.SphereX * 14f, ctx.SphereY * 14f, ctx.SphereZ * 14f) * 1.4f;
                    float f = phase - MathF.Floor(phase);
                    float asym = Math.Clamp(op.P3, 0.1f, 0.9f);
                    float dune = f < asym ? (f / asym) : (1f - (f - asym) / (1f - asym));
                    dune = dune * dune * (3f - 2f * dune);
                    v = (dune * 2f - 1f) * op.P0 * mask;
                    break;
                }

                case ScalarOpCode.Glacier:
                {
                    float temp = op.In0 >= 0 ? regs[op.In0] : 0.2f;
                    float mask = Math.Clamp(op.In1 >= 0 ? regs[op.In1] : 1f, 0f, 1f);
                    var n = _simplexNoises[op.AuxInt0];
                    float latMask = Smoothstep(op.P3 - 0.08f, op.P3 + 0.08f, MathF.Abs(ctx.Latitude));
                    float coldMask = Smoothstep(0.45f, 0.15f, temp);
                    float env = MathF.Max(latMask, coldMask * op.P4) * mask;
                    float freq = MathF.Max(0.0002f, op.P2) * 1000f;
                    float d = MathF.Abs(n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq));
                    float u = 1f - Smoothstep(0f, MathF.Max(0.005f, op.P1), d);
                    v = -(u * u) * op.P0 * env;
                    break;
                }

                case ScalarOpCode.TectonicPlates:
                {
                    float freqMul = MathF.Max(0.05f, op.In0 >= 0 ? regs[op.In0] : 1f);
                    var cell = _cellularNoises[op.AuxInt0];
                    int outKind = op.AuxInt1;
                    float scale = MathF.Sqrt(Math.Clamp(op.P0, 2f, 128f)) * 0.65f * freqMul;
                    var (f1, f2, hash) = cell.Sample3D(
                        ctx.SphereX * scale, ctx.SphereY * scale, ctx.SphereZ * scale,
                        Math.Clamp(op.P4, 0f, 1f), CellularDistanceMode.Euclidean);
                    float edge = MathF.Max(0f, f2 - f1);
                    float bMask = 1f - Smoothstep(0f, MathF.Max(0.005f, op.P1), edge);
                    float plateId = CellularNoise.HashToUnitFloat(hash);
                    if (outKind == 0) v = bMask;
                    else if (outKind == 2) v = plateId;
                    else
                    {
                        float sign = (hash & 1) == 0 ? 1f : -1f;
                        float boundaryDelta = sign > 0f ? bMask * op.P2 : -bMask * op.P3;
                        v = boundaryDelta + (plateId - 0.5f) * 12f;
                    }
                    break;
                }
            }
            regs[i] = v;
        }
    }

    float EvalAtDir(int targetSlot, SN.Vector3 dir, in BiomeEvalContext baseCtx, int depth)
    {
        var subCtx = new BiomeEvalContext
        {
            Latitude = Math.Clamp(dir.Y, -1f, 1f),
            Longitude = MathF.Atan2(dir.Z, dir.X) / MathF.PI,
            Altitude = baseCtx.Altitude,
            SphereX = dir.X,
            SphereY = dir.Y,
            SphereZ = dir.Z,
            Seed = baseCtx.Seed,
        };
        return EvaluateInternal(targetSlot, in subCtx, depth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void AccumulateMerge(int slot, ReadOnlySpan<float> regs, int mode, ref float acc, ref int count)
    {
        if (slot < 0) return;
        float x = regs[slot];
        count++;
        switch (mode)
        {
            case 2: if (x > acc) acc = x; break;
            case 3: if (x < acc) acc = x; break;
            case 4: acc *= x; break;
            default: acc += x; break;
        }
    }

    // ── Shared pure math helpers (also used by BiomeGraphEvaluator) ──

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Smoothstep(float edge0, float edge1, float x)
    {
        float denom = edge1 - edge0;
        if (MathF.Abs(denom) < 1e-6f)
            return x >= edge1 ? 1f : 0f;
        float t = Math.Clamp((x - edge0) / denom, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Remap(float v, float inMin, float inMax, float outMin, float outMax, bool clamp)
    {
        float denom = inMax - inMin;
        float t = MathF.Abs(denom) < 1e-6f ? 0f : (v - inMin) / denom;
        if (clamp) t = Math.Clamp(t, 0f, 1f);
        return outMin + t * (outMax - outMin);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float EvalHeightBand(float alt, float minAlt, float maxAlt, float falloff)
    {
        if (maxAlt < minAlt) (minAlt, maxAlt) = (maxAlt, minAlt);
        float f = MathF.Max(0.0001f, falloff);
        float lo = Smoothstep(minAlt - f, minAlt + f * 0.25f, alt);
        float hi = 1f - Smoothstep(maxAlt - f * 0.25f, maxAlt + f, alt);
        return Math.Clamp(lo * hi, 0f, 1f);
    }

    public static int ParseCurveKind(string? mode) => mode switch
    {
        "Bias" => 1,
        "Gain" => 2,
        "EaseIn" => 3,
        "EaseOut" => 4,
        "S-Curve" or "SCurve" => 5,
        "Bell" => 6,
        _ => 0, // Power
    };

    public static int ParseMergeMode(string? mode) => mode switch
    {
        "Average" => 1,
        "Max" => 2,
        "Min" => 3,
        "Multiply" => 4,
        _ => 0, // Add
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float EvalCurve(float x, int kind, float param)
    {
        float t = Math.Clamp(x, 0f, 1f);
        switch (kind)
        {
            case 1: // Schlick Bias
            {
                float b = Math.Clamp(param, 0.01f, 0.99f);
                return t / (((1f / b) - 2f) * (1f - t) + 1f);
            }
            case 2: // Schlick Gain
            {
                float g = Math.Clamp(param, 0.01f, 0.99f);
                if (t < 0.5f)
                {
                    float u = 2f * t;
                    return 0.5f * (u / (((1f / g) - 2f) * (1f - u) + 1f));
                }
                else
                {
                    float u = 2f * t - 1f;
                    float ig = 1f - g;
                    return 0.5f + 0.5f * (u / (((1f / ig) - 2f) * (1f - u) + 1f));
                }
            }
            case 3: // EaseIn
            {
                float p = Math.Clamp(param, 0.25f, 8f);
                return MathF.Pow(t, p);
            }
            case 4: // EaseOut
            {
                float p = Math.Clamp(param, 0.25f, 8f);
                return 1f - MathF.Pow(1f - t, p);
            }
            case 5: // S-Curve
            {
                float s = t * t * (3f - 2f * t);
                int passes = Math.Clamp((int)MathF.Round(param), 1, 4);
                for (int i = 1; i < passes; i++)
                    s = s * s * (3f - 2f * s);
                return s;
            }
            case 6: // Bell
            {
                float d = (t - 0.5f) * 2f;
                float sharp = Math.Clamp(param, 0.25f, 8f);
                return MathF.Exp(-d * d * sharp * 2f);
            }
            default: // Power
            {
                float p = Math.Clamp(param, 0.05f, 16f);
                return MathF.Pow(t, p);
            }
        }
    }

    // ── Compiler ──

    public static CompiledScalarGraph? Compile(
        BiomeGraph graph,
        out int heightProgramSlot,
        out Dictionary<string, int> nodeMaskSlots,
        int baseSeed = 0)
    {
        heightProgramSlot = -1;
        nodeMaskSlots = new Dictionary<string, int>(StringComparer.Ordinal);

        var compiler = new Compiler(baseSeed);

        var output = graph.OutputNode;
        if (output != null && output.Inputs.Count > 0 && output.Inputs[0].Connection != null)
            heightProgramSlot = compiler.CompilePort(output.Inputs[0]);

        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            var node = graph.Nodes[i];
            var maskPort = node.FindInput("Mask");
            if (maskPort?.Connection != null)
            {
                int slot = compiler.CompilePort(maskPort);
                if (slot >= 0)
                    nodeMaskSlots[node.Id] = slot;
            }
        }

        return compiler.Build();
    }

    /// <summary>Compile a single port (useful for unit tests and ad-hoc scalar evaluation).</summary>
    public static CompiledScalarGraph CompilePort(BiomePort port, out int slot, int baseSeed = 0)
    {
        var compiler = new Compiler(baseSeed);
        slot = compiler.CompilePort(port);
        return compiler.Build() ?? new CompiledScalarGraph(Array.Empty<ScalarOp>(), Array.Empty<SimplexNoise>(), Array.Empty<CellularNoise>());
    }

    sealed class Compiler
    {
        readonly int _baseSeed;
        readonly List<ScalarOp> _ops = new(64);
        readonly List<SimplexNoise> _simplex = new(8);
        readonly Dictionary<int, int> _simplexBySeed = new();
        readonly List<CellularNoise> _cellular = new(4);
        readonly Dictionary<int, int> _cellularBySeed = new();
        readonly List<ValueNoise> _value = new(4);
        readonly Dictionary<int, int> _valueBySeed = new();
        readonly List<PerlinNoise> _perlin = new(4);
        readonly Dictionary<int, int> _perlinBySeed = new();
        readonly List<WhiteNoise> _white = new(4);
        readonly Dictionary<int, int> _whiteBySeed = new();
        readonly List<PeriodicNoise> _periodic = new(4);
        readonly Dictionary<int, int> _periodicBySeed = new();
        readonly List<CurlNoise> _curl = new(4);
        readonly Dictionary<int, int> _curlBySeed = new();
        readonly Dictionary<string, int> _portSlots = new(StringComparer.Ordinal);
        readonly HashSet<string> _visiting = new(StringComparer.Ordinal);

        public Compiler(int baseSeed) => _baseSeed = baseSeed;

        int GetSimplex(int seed)
        {
            if (_simplexBySeed.TryGetValue(seed, out int idx)) return idx;
            idx = _simplex.Count;
            _simplex.Add(new SimplexNoise(seed));
            _simplexBySeed[seed] = idx;
            return idx;
        }

        int GetCellular(int seed)
        {
            if (_cellularBySeed.TryGetValue(seed, out int idx)) return idx;
            idx = _cellular.Count;
            _cellular.Add(new CellularNoise(seed));
            _cellularBySeed[seed] = idx;
            return idx;
        }

        int GetValue(int seed)
        {
            if (_valueBySeed.TryGetValue(seed, out int idx)) return idx;
            idx = _value.Count;
            _value.Add(new ValueNoise(seed));
            _valueBySeed[seed] = idx;
            return idx;
        }

        int GetPerlin(int seed)
        {
            if (_perlinBySeed.TryGetValue(seed, out int idx)) return idx;
            idx = _perlin.Count;
            _perlin.Add(new PerlinNoise(seed));
            _perlinBySeed[seed] = idx;
            return idx;
        }

        int GetWhite(int seed)
        {
            if (_whiteBySeed.TryGetValue(seed, out int idx)) return idx;
            idx = _white.Count;
            _white.Add(new WhiteNoise(seed));
            _whiteBySeed[seed] = idx;
            return idx;
        }

        int GetPeriodic(int seed)
        {
            if (_periodicBySeed.TryGetValue(seed, out int idx)) return idx;
            idx = _periodic.Count;
            _periodic.Add(new PeriodicNoise(seed));
            _periodicBySeed[seed] = idx;
            return idx;
        }

        int GetCurl(int seed)
        {
            if (_curlBySeed.TryGetValue(seed, out int idx)) return idx;
            idx = _curl.Count;
            _curl.Add(new CurlNoise(seed));
            _curlBySeed[seed] = idx;
            return idx;
        }

        int Emit(ScalarOp op)
        {
            int idx = _ops.Count;
            _ops.Add(op);
            return idx;
        }

        int CompileInput(BiomeNode node, int index, float fallback)
        {
            if (index >= 0 && index < node.Inputs.Count && node.Inputs[index].Connection != null)
                return CompilePort(node.Inputs[index].Connection!);
            return Emit(new ScalarOp(ScalarOpCode.Const, p0: fallback));
        }

        int CompileOptionalInput(BiomeNode node, int index)
        {
            if (index >= 0 && index < node.Inputs.Count && node.Inputs[index].Connection != null)
                return CompilePort(node.Inputs[index].Connection!);
            return -1;
        }

        public int CompilePort(BiomePort port)
        {
            if (!port.IsOutput)
            {
                if (port.Connection != null)
                    return CompilePort(port.Connection);
                float def = port.DefaultValue.Length > 0 ? port.DefaultValue[0] : 0f;
                return Emit(new ScalarOp(ScalarOpCode.Const, p0: def));
            }

            string key = port.Owner.Id + ":" + port.Name;
            if (_portSlots.TryGetValue(key, out int existing))
                return existing;

            if (!_visiting.Add(key))
                return Emit(new ScalarOp(ScalarOpCode.Const, p0: 0f));

            int slot = CompileNodeOutput(port.Owner, port);
            _visiting.Remove(key);
            _portSlots[key] = slot;
            return slot;
        }

        int CompileNodeOutput(BiomeNode node, BiomePort port)
        {
            switch (node)
            {
                case BiomeCoordinateNode:
                    return port.Name switch
                    {
                        "Longitude" => Emit(new ScalarOp(ScalarOpCode.CoordLon)),
                        "Altitude" => Emit(new ScalarOp(ScalarOpCode.CoordAlt)),
                        _ => Emit(new ScalarOp(ScalarOpCode.CoordLat)),
                    };

                case BiomeNoiseNode nn:
                {
                    int fSlot = CompileOptionalInput(nn, 0);
                    int oSlot = CompileOptionalInput(nn, 1);
                    int nIdx = GetSimplex(_baseSeed + nn.Seed + 17);
                    int mode = nn.NoiseMode == "Ridged" ? 1 : (nn.NoiseMode == "Billow" ? 2 : 0);
                    return Emit(new ScalarOp(ScalarOpCode.SimplexNoise, in0: fSlot, in1: oSlot,
                        auxInt0: nIdx, auxInt1: mode, p0: nn.Frequency, p1: nn.Octaves));
                }

                case BiomeCellularNoiseNode cn:
                {
                    int fSlot = CompileOptionalInput(cn, 0);
                    int jSlot = CompileOptionalInput(cn, 1);
                    int cIdx = GetCellular(_baseSeed + cn.Seed + 31);
                    int outKind = port.Name switch
                    {
                        "F2MinusF1" => 1,
                        "CellId" => 2,
                        _ => 0,
                    };
                    int aux1 = ((int)cn.DistanceMode & 0xF) | (outKind << 4);
                    return Emit(new ScalarOp(ScalarOpCode.CellularNoise, in0: fSlot, in1: jSlot,
                        auxInt0: cIdx, auxInt1: aux1, p0: cn.Frequency, p1: cn.Jitter));
                }

                case BiomeValueNoiseNode vn:
                {
                    int fSlot = CompileOptionalInput(vn, 0);
                    int oSlot = CompileOptionalInput(vn, 1);
                    int nIdx = GetValue(_baseSeed + vn.Seed + 41);
                    return Emit(new ScalarOp(ScalarOpCode.ValueNoise, in0: fSlot, in1: oSlot,
                        auxInt0: nIdx, p0: vn.Frequency, p1: vn.Octaves));
                }

                case BiomePerlinNoiseNode pn:
                {
                    int fSlot = CompileOptionalInput(pn, 0);
                    int oSlot = CompileOptionalInput(pn, 1);
                    int nIdx = GetPerlin(_baseSeed + pn.Seed + 43);
                    return Emit(new ScalarOp(ScalarOpCode.PerlinNoise, in0: fSlot, in1: oSlot,
                        auxInt0: nIdx, p0: pn.Frequency, p1: pn.Octaves));
                }

                case BiomeWhiteNoiseNode wn:
                {
                    int fSlot = CompileOptionalInput(wn, 0);
                    int nIdx = GetWhite(_baseSeed + wn.Seed + 47);
                    int signed = port.Name == "Signed" ? 1 : 0;
                    return Emit(new ScalarOp(ScalarOpCode.WhiteNoise, in0: fSlot,
                        auxInt0: nIdx, auxInt1: signed, p0: wn.Frequency));
                }

                case BiomePeriodicNoiseNode pr:
                {
                    int fSlot = CompileOptionalInput(pr, 0);
                    int pSlot = CompileOptionalInput(pr, 1);
                    int nIdx = GetPeriodic(_baseSeed + pr.Seed + 53);
                    return Emit(new ScalarOp(ScalarOpCode.PeriodicNoise, in0: fSlot, in1: pSlot,
                        auxInt0: nIdx, p0: pr.Frequency, p1: pr.Period));
                }

                case BiomeCurlNoiseNode cu:
                {
                    int fSlot = CompileOptionalInput(cu, 0);
                    int nIdx = GetCurl(_baseSeed + cu.Seed + 59);
                    int outKind = port.Name switch
                    {
                        "FlowY" => 1,
                        "FlowZ" => 2,
                        "Magnitude" => 3,
                        _ => 0,
                    };
                    return Emit(new ScalarOp(ScalarOpCode.CurlNoise, in0: fSlot,
                        auxInt0: nIdx, auxInt1: outKind, p0: cu.Frequency));
                }

                case BiomeTemperatureNode tn:
                {
                    int lw = CompileOptionalInput(tn, 0);
                    int nw = CompileOptionalInput(tn, 1);
                    int nIdx = GetSimplex(_baseSeed + 5000);
                    return Emit(new ScalarOp(ScalarOpCode.Temperature, in0: lw, in1: nw,
                        auxInt0: nIdx, p0: tn.LatitudeWeight, p1: tn.NoiseWeight));
                }

                case BiomeMoistureNode mn:
                {
                    int sSlot = CompileOptionalInput(mn, 0);
                    int nIdx = GetSimplex(_baseSeed + 6000);
                    return Emit(new ScalarOp(ScalarOpCode.Moisture, in0: sSlot,
                        auxInt0: nIdx, p0: mn.NoiseScale));
                }

                case BiomeHeightNode hn:
                {
                    int nSlot = CompileOptionalInput(hn, 0);
                    int bSlot = CompileOptionalInput(hn, 1);
                    int aSlot = CompileOptionalInput(hn, 2);
                    return Emit(new ScalarOp(ScalarOpCode.Height, in0: nSlot, in1: bSlot, in2: aSlot,
                        p0: hn.BaseHeight, p1: hn.Amplitude));
                }

                case BiomeAltitudeNode an:
                {
                    int rSlot = CompileOptionalInput(an, 0);
                    int sSlot = CompileOptionalInput(an, 1);
                    int mSlot = CompileOptionalInput(an, 2);
                    return Emit(new ScalarOp(ScalarOpCode.Altitude, in0: rSlot, in1: sSlot, in2: mSlot,
                        p0: an.SeaLevel, p1: an.MaxHeight));
                }

                case BiomeBlendNode bn:
                {
                    int a = CompileOptionalInput(bn, 0);
                    int b = CompileOptionalInput(bn, 1);
                    int w = CompileOptionalInput(bn, 2);
                    return Emit(new ScalarOp(ScalarOpCode.Blend, in0: a, in1: b, in2: w,
                        p0: bn.Inputs[0].DefaultValue[0], p1: bn.Inputs[1].DefaultValue[0], p2: bn.Inputs[2].DefaultValue[0]));
                }

                case BiomeMathNode mn:
                {
                    int a = CompileOptionalInput(mn, 0);
                    int b = CompileOptionalInput(mn, 1);
                    return Emit(new ScalarOp(ScalarOpCode.Math, in0: a, in1: b,
                        auxInt0: (int)mn.Operation,
                        p0: mn.Inputs[0].DefaultValue[0], p1: mn.Inputs[1].DefaultValue[0]));
                }

                case BiomeMaskNode mk:
                {
                    int a = CompileOptionalInput(mk, 0);
                    int b = CompileOptionalInput(mk, 1);
                    return Emit(new ScalarOp(ScalarOpCode.Mask, in0: a, in1: b,
                        auxInt0: (int)mk.BlendMode,
                        p0: mk.Inputs[0].DefaultValue[0], p1: mk.Inputs[1].DefaultValue[0]));
                }

                case BiomeRemapNode rm:
                {
                    int vSlot = CompileOptionalInput(rm, 0);
                    int i0 = CompileOptionalInput(rm, 1);
                    int i1 = CompileOptionalInput(rm, 2);
                    int o0 = CompileOptionalInput(rm, 3);
                    int o1 = CompileOptionalInput(rm, 4);
                    return Emit(new ScalarOp(ScalarOpCode.Remap, in0: vSlot, in1: i0, in2: i1, in3: o0, in4: o1,
                        auxInt0: rm.ClampOutput ? 1 : 0,
                        p0: rm.Inputs[0].DefaultValue[0], p1: rm.InMin, p2: rm.InMax, p3: rm.OutMin, p4: rm.OutMax));
                }

                case BiomeCurveNode cv:
                {
                    int vSlot = CompileOptionalInput(cv, 0);
                    return Emit(new ScalarOp(ScalarOpCode.Curve, in0: vSlot,
                        auxInt0: ParseCurveKind(cv.Mode),
                        p0: cv.Inputs[0].DefaultValue[0], p1: cv.Parameter));
                }

                case BiomeClampNode cl:
                {
                    int vSlot = CompileOptionalInput(cl, 0);
                    int lo = CompileOptionalInput(cl, 1);
                    int hi = CompileOptionalInput(cl, 2);
                    return Emit(new ScalarOp(ScalarOpCode.Clamp, in0: vSlot, in1: lo, in2: hi,
                        p0: cl.Inputs[0].DefaultValue[0], p1: cl.Min, p2: cl.Max));
                }

                case BiomeInvertNode inv:
                {
                    int vSlot = CompileOptionalInput(inv, 0);
                    return Emit(new ScalarOp(ScalarOpCode.Invert, in0: vSlot,
                        auxInt0: inv.SignedMode ? 1 : 0, p0: inv.Inputs[0].DefaultValue[0]));
                }

                case BiomeSmoothstepNode ss:
                {
                    int vSlot = CompileOptionalInput(ss, 0);
                    int e0 = CompileOptionalInput(ss, 1);
                    int e1 = CompileOptionalInput(ss, 2);
                    return Emit(new ScalarOp(ScalarOpCode.Smoothstep, in0: vSlot, in1: e0, in2: e1,
                        p0: ss.Inputs[0].DefaultValue[0], p1: ss.Edge0, p2: ss.Edge1));
                }

                case BiomeHeightBandNode hb:
                {
                    int aSlot = CompileOptionalInput(hb, 0);
                    return Emit(new ScalarOp(ScalarOpCode.HeightBand, in0: aSlot,
                        p0: hb.MinAltitude, p1: hb.MaxAltitude, p2: hb.Falloff));
                }

                case BiomeCurvatureSlopeNode sc:
                {
                    int hSlot = CompileOptionalInput(sc, 0);
                    int outKind = port.Name switch
                    {
                        "Convexity" => 1,
                        "Concavity" => 2,
                        _ => 0,
                    };
                    return Emit(new ScalarOp(ScalarOpCode.SlopeCurvature, in0: hSlot,
                        auxInt0: outKind, p0: sc.SampleRadius, p1: sc.SlopeScale, p2: sc.CurvatureScale));
                }

                case BiomeGraphMergeNode gm:
                {
                    int s0 = CompileOptionalInput(gm, 0);
                    int s1 = CompileOptionalInput(gm, 1);
                    int s2 = CompileOptionalInput(gm, 2);
                    int s3 = CompileOptionalInput(gm, 3);
                    return Emit(new ScalarOp(ScalarOpCode.GraphMerge, in0: s0, in1: s1, in2: s2, in3: s3,
                        auxInt0: ParseMergeMode(gm.BlendMode)));
                }

                case BiomeErosionNode en:
                {
                    int sSlot = CompileOptionalInput(en, 0);
                    int fSlot = CompileOptionalInput(en, 1);
                    int nIdx = GetSimplex(_baseSeed + 9000);
                    return Emit(new ScalarOp(ScalarOpCode.Erosion, in0: sSlot, in1: fSlot,
                        auxInt0: nIdx, p0: en.Strength, p1: en.Frequency));
                }

                case BiomeSlopeNode sn:
                    return Emit(new ScalarOp(ScalarOpCode.Slope, p0: sn.SlopeScale));

                case BiomeCaveNode cv:
                {
                    int tSlot = CompileOptionalInput(cv, 1);
                    return Emit(new ScalarOp(ScalarOpCode.Cave, in0: tSlot, p0: cv.Threshold));
                }

                case BiomeContinentNode ct:
                {
                    int fSlot = CompileOptionalInput(ct, 0);
                    int tSlot = CompileOptionalInput(ct, 1);
                    int nIdx = GetSimplex(_baseSeed + ct.Seed + 11000);
                    return Emit(new ScalarOp(ScalarOpCode.Continent, in0: fSlot, in1: tSlot,
                        auxInt0: nIdx, p0: ct.Frequency, p1: ct.Threshold, p2: ct.Strength));
                }

                case BiomeDomainWarpNode dw:
                {
                    int vSlot = CompileOptionalInput(dw, 0);
                    int sSlot = CompileOptionalInput(dw, 1);
                    int nIdx = GetSimplex(_baseSeed + dw.Seed + 12000);
                    return Emit(new ScalarOp(ScalarOpCode.DomainWarp, in0: vSlot, in1: sSlot,
                        auxInt0: nIdx, p0: 0f, p1: dw.Strength, p2: dw.Frequency));
                }

                case BiomeLatitudeBandNode lb:
                    return Emit(new ScalarOp(ScalarOpCode.LatitudeBand, p0: lb.MinLatitude, p1: lb.MaxLatitude));

                case BiomeRainShadowNode rs:
                {
                    int mSlot = CompileOptionalInput(rs, 0);
                    int sSlot = CompileOptionalInput(rs, 1);
                    return Emit(new ScalarOp(ScalarOpCode.RainShadow, in0: mSlot, in1: sSlot,
                        p0: 0.5f, p1: rs.Strength));
                }

                case BiomeClimateNode cl:
                {
                    int t = CompileOptionalInput(cl, 0);
                    int m = CompileOptionalInput(cl, 1);
                    int a = CompileOptionalInput(cl, 2);
                    return Emit(new ScalarOp(ScalarOpCode.Climate, in0: t, in1: m, in2: a,
                        p0: cl.LatitudeWeight, p1: cl.AltitudeLapse, p2: cl.MoistureWeight));
                }

                case BiomeSelectNode sel:
                {
                    int t = CompileOptionalInput(sel, 0);
                    int m = CompileOptionalInput(sel, 1);
                    int a = CompileOptionalInput(sel, 2);
                    return Emit(new ScalarOp(ScalarOpCode.Select, in0: t, in1: m, in2: a));
                }

                case BiomeMountainRangeNode mr:
                {
                    int mSlot = CompileOptionalInput(mr, 0);
                    int hSlot = CompileOptionalInput(mr, 1);
                    int nIdx = GetSimplex(_baseSeed + mr.Seed + 13100);
                    int outKind = port.Name == "RidgeMask" ? 1 : 0;
                    int aux1 = (Math.Clamp(mr.RidgeCount, 1, 8) & 0xF) | (outKind << 4);
                    return Emit(new ScalarOp(ScalarOpCode.MountainRange, in0: mSlot, in1: hSlot,
                        auxInt0: nIdx, auxInt1: aux1,
                        p0: mr.Height, p1: mr.Frequency, p2: mr.Sharpness, p3: mr.WarpStrength));
                }

                case BiomeCanyonNode cy:
                {
                    int mSlot = CompileOptionalInput(cy, 0);
                    int dSlot = CompileOptionalInput(cy, 1);
                    int nIdx = GetSimplex(_baseSeed + cy.Seed + 13200);
                    int outKind = port.Name == "CanyonMask" ? 1 : 0;
                    int aux1 = (Math.Clamp(cy.TerraceSteps, 0, 15) & 0xF) | (outKind << 4);
                    return Emit(new ScalarOp(ScalarOpCode.Canyon, in0: mSlot, in1: dSlot,
                        auxInt0: nIdx, auxInt1: aux1,
                        p0: cy.Depth, p1: cy.Width, p2: cy.WallSteepness, p3: cy.Frequency, p4: cy.Meander));
                }

                case BiomePlateauNode pl:
                {
                    int mSlot = CompileOptionalInput(pl, 0);
                    int hSlot = CompileOptionalInput(pl, 1);
                    int nIdx = GetSimplex(_baseSeed + pl.Seed + 13300);
                    int outKind = port.Name == "MesaTopMask" ? 1 : 0;
                    return Emit(new ScalarOp(ScalarOpCode.Plateau, in0: mSlot, in1: hSlot,
                        auxInt0: nIdx, auxInt1: outKind,
                        p0: pl.Height, p1: pl.TopFlatness, p2: pl.RimSteepness, p3: pl.Frequency, p4: pl.Threshold));
                }

                case BiomeTerraceNode tr:
                {
                    int hSlot = CompileOptionalInput(tr, 0);
                    int mSlot = CompileOptionalInput(tr, 1);
                    return Emit(new ScalarOp(ScalarOpCode.Terrace, in0: hSlot, in1: mSlot,
                        auxInt0: tr.StepCount,
                        p0: tr.Sharpness, p1: tr.MinAltitude, p2: tr.MaxAltitude, p3: tr.Strength));
                }

                case BiomeArchipelagoNode ar:
                {
                    int mSlot = CompileOptionalInput(ar, 0);
                    int nIdx = GetSimplex(_baseSeed + ar.Seed + 13400);
                    int outKind = port.Name == "HeightDelta" ? 1 : 0;
                    return Emit(new ScalarOp(ScalarOpCode.Archipelago, in0: mSlot,
                        auxInt0: nIdx, auxInt1: outKind,
                        p0: ar.IslandScale, p1: ar.Density, p2: ar.MaxHeight, p3: ar.AtollRingBias));
                }

                case BiomeSandDunesNode sd:
                {
                    int mSlot = CompileOptionalInput(sd, 0);
                    int nIdx = GetSimplex(_baseSeed + sd.Seed + 13500);
                    return Emit(new ScalarOp(ScalarOpCode.SandDunes, in0: mSlot,
                        auxInt0: nIdx,
                        p0: sd.Amplitude, p1: sd.Wavelength, p2: sd.WindDirectionDeg, p3: sd.Asymmetry));
                }

                case BiomeGlacierNode gl:
                {
                    int tSlot = CompileOptionalInput(gl, 0);
                    int mSlot = CompileOptionalInput(gl, 1);
                    int nIdx = GetSimplex(_baseSeed + gl.Seed + 13600);
                    return Emit(new ScalarOp(ScalarOpCode.Glacier, in0: tSlot, in1: mSlot,
                        auxInt0: nIdx,
                        p0: gl.Depth, p1: gl.Width, p2: gl.Frequency, p3: gl.MinLatitude, p4: gl.IceBias));
                }

                case BiomeTectonicPlatesNode tp:
                {
                    int fSlot = CompileOptionalInput(tp, 0);
                    int cIdx = GetCellular(_baseSeed + tp.Seed + 13700);
                    int outKind = port.Name switch
                    {
                        "ElevationBias" => 1,
                        "PlateId" => 2,
                        _ => 0,
                    };
                    return Emit(new ScalarOp(ScalarOpCode.TectonicPlates, in0: fSlot,
                        auxInt0: cIdx, auxInt1: outKind,
                        p0: tp.PlateCount, p1: tp.BoundaryWidth, p2: tp.UpliftHeight, p3: tp.TrenchDepth, p4: tp.Jitter));
                }

                case BiomeCraterNode crater:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: -crater.Depth * crater.Density));

                case BiomeVolcanoNode volcano:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: volcano.Height * volcano.Density));

                case BiomeCliffNode cliff:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: cliff.Strength * cliff.SlopeBias));

                case BiomeSeasonNode season:
                    return Emit(new ScalarOp(ScalarOpCode.Const,
                        p0: port.Name == "SnowLine" ? season.SnowLineAltitude : season.GrowthMultiplier));

                case BiomeFloraLayerNode flora:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: flora.GrassDensity * 0.5f + flora.TreeDensity * 0.5f));

                case BiomeScatterLayerNode scatter:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: scatter.RockDensity));

                case BiomeFaunaLayerNode fauna:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: fauna.Density));

                case BiomeUnderwaterLifeNode uw:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: uw.KelpDensity));

                case BiomeResourceVeinNode rv:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: rv.Density));

                case BiomeAtmosphereNode atm:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: atm.RayleighStrength));

                case BiomeWeatherProfileNode wp:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: wp.RainChance));

                case BiomeCloudLayerNode cl:
                    return CompileInput(cl, 0, cl.Coverage);

                case BiomeIceSheetNode ice:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: ice.Coverage));

                case BiomeWetlandNode wet:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: wet.ReedDensity));

                default:
                    return Emit(new ScalarOp(ScalarOpCode.Const, p0: port.DefaultValue.Length > 0 ? port.DefaultValue[0] : 0f));
            }
        }

        public CompiledScalarGraph? Build()
        {
            if (_ops.Count == 0) return null;
            return new CompiledScalarGraph(
                _ops.ToArray(),
                _simplex.ToArray(),
                _cellular.ToArray(),
                _value.ToArray(),
                _perlin.ToArray(),
                _white.ToArray(),
                _periodic.ToArray(),
                _curl.ToArray());
        }
    }

    static ulong ComputeHash(ScalarOp[] ops)
    {
        ulong h = 14695981039346656037UL;
        void Mix(ulong v) { h ^= v; h *= 1099511628211UL; }
        void MixF(float f) => Mix((ulong)BitConverter.SingleToInt32Bits(f));

        Mix((ulong)ops.Length);
        for (int i = 0; i < ops.Length; i++)
        {
            ref readonly var op = ref ops[i];
            Mix((ulong)op.Code);
            Mix((ulong)op.In0);
            Mix((ulong)op.In1);
            Mix((ulong)op.In2);
            Mix((ulong)op.In3);
            Mix((ulong)op.In4);
            Mix((ulong)op.AuxInt0);
            Mix((ulong)op.AuxInt1);
            MixF(op.P0);
            MixF(op.P1);
            MixF(op.P2);
            MixF(op.P3);
            MixF(op.P4);
        }
        return h;
    }
}
