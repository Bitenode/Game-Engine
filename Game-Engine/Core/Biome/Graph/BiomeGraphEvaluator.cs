#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Noise;
using SN = System.Numerics;

namespace Game_Engine.Core.Biome.Graph;

/// <summary>
/// Compile-time / bake-time sample context for evaluating float ports.
/// Not used per-voxel at runtime — only while compiling a <see cref="BiomeGraphResult"/>.
/// </summary>
public readonly struct BiomeEvalContext
{
    public float Latitude { get; init; }
    public float Longitude { get; init; }
    public float Altitude { get; init; }
    public float SphereX { get; init; }
    public float SphereY { get; init; }
    public float SphereZ { get; init; }
    public int Seed { get; init; }

    public static BiomeEvalContext EquatorMid => new()
    {
        Latitude = 0f,
        Longitude = 0f,
        Altitude = 0.35f,
        SphereX = 1f,
        SphereY = 0f,
        SphereZ = 0f,
        Seed = 0
    };
}

/// <summary>
/// Walks graph connections and evaluates float math/noise/blend nodes at compile time.
/// </summary>
public static class BiomeGraphEvaluator
{
    /// <summary>Compile-time float walk. Alias used by <see cref="BiomeGraph.EvaluateFloat"/>.</summary>
    public static float EvaluateFloat(BiomePort? port, in BiomeEvalContext ctx, Dictionary<string, float>? cache = null) =>
        EvaluatePort(port, in ctx, cache);

    public static float EvaluatePort(BiomePort? port, in BiomeEvalContext ctx, Dictionary<string, float>? cache = null)
    {
        if (port == null) return 0f;
        if (!port.IsOutput)
        {
            if (port.Connection != null)
                return EvaluatePort(port.Connection, in ctx, cache);
            return port.DefaultValue.Length > 0 ? port.DefaultValue[0] : 0f;
        }

        cache ??= new Dictionary<string, float>(64);
        string key = port.Owner.Id + ":" + port.Name;
        if (cache.TryGetValue(key, out float hit))
            return hit;

        float value = EvaluateOutput(port.Owner, port, in ctx, cache);
        cache[key] = value;
        return value;
    }

    public static float EvaluateInput(BiomeNode node, int index, in BiomeEvalContext ctx, Dictionary<string, float>? cache = null)
    {
        if (index < 0 || index >= node.Inputs.Count)
            return 0f;
        return EvaluatePort(node.Inputs[index], in ctx, cache);
    }

    static float EvaluateOutput(BiomeNode node, BiomePort port, in BiomeEvalContext ctx, Dictionary<string, float> cache)
    {
        switch (node)
        {
            case BiomeCoordinateNode:
                return port.Name switch
                {
                    "Latitude" => ctx.Latitude,
                    "Longitude" => ctx.Longitude,
                    "Altitude" => ctx.Altitude,
                    _ => ctx.Latitude
                };

            case BiomeNoiseNode nn:
            {
                float freq = MathF.Max(0.00001f, ResolvePropOrInput(nn, 0, nn.Frequency, in ctx, cache));
                int octaves = Math.Clamp((int)ResolvePropOrInput(nn, 1, nn.Octaves, in ctx, cache), 1, 12);
                var noise = new SimplexNoise(ctx.Seed + nn.Seed + 17);
                float x = ctx.SphereX * freq * 1000f;
                float y = ctx.SphereY * freq * 1000f;
                float z = ctx.SphereZ * freq * 1000f;
                float amp = 1f, sum = 0f, norm = 0f;
                float lac = 2f, pers = 0.5f;
                for (int o = 0; o < octaves; o++)
                {
                    float n = noise.Noise3D(x, y, z);
                    if (nn.NoiseMode == "Ridged") n = 1f - MathF.Abs(n);
                    else if (nn.NoiseMode == "Billow") n = MathF.Abs(n);
                    sum += n * amp;
                    norm += amp;
                    amp *= pers;
                    x *= lac; y *= lac; z *= lac;
                }
                return norm > 1e-6f ? sum / norm : 0f;
            }

            case BiomeTemperatureNode tn:
            {
                float latW = ResolvePropOrInput(tn, 0, tn.LatitudeWeight, in ctx, cache);
                float noiseW = ResolvePropOrInput(tn, 1, tn.NoiseWeight, in ctx, cache);
                float lat = 1f - MathF.Abs(ctx.Latitude);
                var noise = new SimplexNoise(ctx.Seed + 5000);
                float n = noise.Noise3D(ctx.SphereX * 2f, ctx.SphereY * 2f, ctx.SphereZ * 2f) * 0.5f + 0.5f;
                return Math.Clamp(lat * latW * (1f - noiseW) + n * noiseW, 0f, 1f);
            }

            case BiomeMoistureNode mn:
            {
                float scale = ResolvePropOrInput(mn, 0, mn.NoiseScale, in ctx, cache);
                var noise = new SimplexNoise(ctx.Seed + 6000);
                float n = noise.Noise3D(ctx.SphereX * scale, ctx.SphereY * scale, ctx.SphereZ * scale);
                return Math.Clamp(n * 0.5f + 0.5f, 0f, 1f);
            }

            case BiomeHeightNode hn:
            {
                float noise = EvaluateInput(hn, 0, in ctx, cache);
                float baseH = ResolvePropOrInput(hn, 1, hn.BaseHeight, in ctx, cache);
                float amp = ResolvePropOrInput(hn, 2, hn.Amplitude, in ctx, cache);
                return baseH + noise * amp;
            }

            case BiomeAltitudeNode an:
            {
                float raw = EvaluateInput(an, 0, in ctx, cache);
                float sea = ResolvePropOrInput(an, 1, an.SeaLevel, in ctx, cache);
                float maxH = MathF.Max(1e-4f, ResolvePropOrInput(an, 2, an.MaxHeight, in ctx, cache));
                return Math.Clamp((raw - sea) / maxH, 0f, 1f);
            }

            case BiomeBlendNode:
            {
                float a = EvaluateInput(node, 0, in ctx, cache);
                float b = EvaluateInput(node, 1, in ctx, cache);
                float w = Math.Clamp(EvaluateInput(node, 2, in ctx, cache), 0f, 1f);
                return a * (1f - w) + b * w;
            }

            case BiomeMathNode math:
            {
                float a = EvaluateInput(math, 0, in ctx, cache);
                float b = EvaluateInput(math, 1, in ctx, cache);
                return math.Operation switch
                {
                    BiomeMathOp.Add => a + b,
                    BiomeMathOp.Subtract => a - b,
                    BiomeMathOp.Multiply => a * b,
                    BiomeMathOp.Divide => MathF.Abs(b) < 1e-8f ? 0f : a / b,
                    BiomeMathOp.Clamp => Math.Clamp(a, 0f, b > 0f ? b : 1f),
                    BiomeMathOp.Smoothstep => Smoothstep(0f, b > 0f ? b : 1f, a),
                    BiomeMathOp.Remap => Remap(a, 0f, 1f, 0f, b),
                    BiomeMathOp.Min => MathF.Min(a, b),
                    BiomeMathOp.Max => MathF.Max(a, b),
                    _ => a + b
                };
            }

            case BiomeMaskNode mask:
            {
                float a = EvaluateInput(mask, 0, in ctx, cache);
                float b = EvaluateInput(mask, 1, in ctx, cache);
                return mask.BlendMode switch
                {
                    BiomeMaskBlendMode.Add => Math.Clamp(a + b, 0f, 1f),
                    BiomeMaskBlendMode.Multiply => a * b,
                    BiomeMaskBlendMode.Screen => 1f - (1f - a) * (1f - b),
                    BiomeMaskBlendMode.Overlay => a < 0.5f ? 2f * a * b : 1f - 2f * (1f - a) * (1f - b),
                    BiomeMaskBlendMode.Subtract => Math.Clamp(a - b, 0f, 1f),
                    _ => a * b
                };
            }

            case BiomeErosionNode en:
            {
                float strength = ResolvePropOrInput(en, 0, en.Strength, in ctx, cache);
                float freq = ResolvePropOrInput(en, 1, en.Frequency, in ctx, cache);
                var noise = new SimplexNoise(ctx.Seed + 9000);
                float e = noise.Noise3D(ctx.SphereX * freq * 1000f, ctx.SphereY * freq * 1000f, ctx.SphereZ * freq * 1000f);
                return Math.Clamp((e * 0.5f + 0.5f) * strength, 0f, 1f);
            }

            case BiomeSlopeNode sn:
                return sn.SlopeScale * 0.5f;

            case BiomeCaveNode cn:
                return ResolvePropOrInput(cn, 1, cn.Threshold, in ctx, cache);

            case BiomeSelectNode:
            {
                float t = EvaluateInput(node, 0, in ctx, cache);
                float m = EvaluateInput(node, 1, in ctx, cache);
                float a = EvaluateInput(node, 2, in ctx, cache);
                // Pack a continuous classifier hint; runtime BiomeMap uses T/M/A separately.
                return Math.Clamp(t * 0.45f + m * 0.35f + a * 0.2f, 0f, 1f);
            }

            case BiomeRiverNode rn:
                return port.Name == "RiverDepth" ? rn.RiverDepth : rn.RiverWidth;

            case BiomeContinentNode cn:
            {
                float freq = ResolvePropOrInput(cn, 0, cn.Frequency, in ctx, cache);
                float thresh = ResolvePropOrInput(cn, 1, cn.Threshold, in ctx, cache);
                var noise = new SimplexNoise(ctx.Seed + cn.Seed + 11000);
                float n = noise.Noise3D(ctx.SphereX * freq * 1000f, ctx.SphereY * freq * 1000f, ctx.SphereZ * freq * 1000f);
                return n * 0.5f + 0.5f >= thresh ? cn.Strength : 0f;
            }

            case BiomeCraterNode crater:
                return -ResolvePropOrInput(crater, 1, crater.Depth, in ctx, cache) * crater.Density;

            case BiomeVolcanoNode volcano:
                return ResolvePropOrInput(volcano, 1, volcano.Height, in ctx, cache) * volcano.Density;

            case BiomeCliffNode cliff:
                return ResolvePropOrInput(cliff, 0, cliff.Strength, in ctx, cache) * cliff.SlopeBias;

            case BiomeDomainWarpNode warp:
            {
                float value = EvaluateInput(warp, 0, in ctx, cache);
                float strength = ResolvePropOrInput(warp, 1, warp.Strength, in ctx, cache);
                var noise = new SimplexNoise(ctx.Seed + warp.Seed + 12000);
                float w = noise.Noise3D(ctx.SphereX * warp.Frequency * 1000f, ctx.SphereY * warp.Frequency * 1000f, ctx.SphereZ * warp.Frequency * 1000f);
                return value + w * strength;
            }

            case BiomeClimateNode climate:
            {
                float t = EvaluateInput(climate, 0, in ctx, cache);
                float m = EvaluateInput(climate, 1, in ctx, cache);
                float a = EvaluateInput(climate, 2, in ctx, cache);
                float cooled = t - a * climate.AltitudeLapse;
                return Math.Clamp(cooled * climate.LatitudeWeight * 0.5f + m * climate.MoistureWeight * 0.5f, 0f, 1f);
            }

            case BiomeRainShadowNode rs:
            {
                float moisture = EvaluateInput(rs, 0, in ctx, cache);
                float strength = ResolvePropOrInput(rs, 1, rs.Strength, in ctx, cache);
                return Math.Clamp(moisture * (1f - strength * 0.5f), 0f, 1f);
            }

            case BiomeSeasonNode season:
                return port.Name == "SnowLine" ? season.SnowLineAltitude : season.GrowthMultiplier;

            case BiomeLatitudeBandNode band:
            {
                bool inside = ctx.Latitude >= band.MinLatitude && ctx.Latitude <= band.MaxLatitude;
                return inside ? 1f : 0f;
            }

            case BiomeFloraLayerNode flora:
                return flora.GrassDensity * 0.5f + flora.TreeDensity * 0.5f;

            case BiomeScatterLayerNode scatter:
                return scatter.RockDensity;

            case BiomeFaunaLayerNode fauna:
                return fauna.Density;

            case BiomeUnderwaterLifeNode uw:
                return uw.KelpDensity;

            case BiomeResourceVeinNode vein:
                return vein.Density;

            case BiomeAtmosphereNode atm:
                return atm.RayleighStrength;

            case BiomeWeatherProfileNode wp:
                return wp.RainChance;

            case BiomeCloudLayerNode cloud:
                return ResolvePropOrInput(cloud, 0, cloud.Coverage, in ctx, cache);

            case BiomeIceSheetNode ice:
                return ice.Coverage;

            case BiomeWetlandNode wet:
                return wet.ReedDensity;

            case BiomeCellularNoiseNode cn:
            {
                float freq = MathF.Max(0.00001f, ResolvePropOrInput(cn, 0, cn.Frequency, in ctx, cache));
                float jitter = Math.Clamp(ResolvePropOrInput(cn, 1, cn.Jitter, in ctx, cache), 0f, 1f);
                var cell = new CellularNoise(ctx.Seed + cn.Seed + 31);
                float scale = freq * 1000f;
                var (f1, f2, hash) = cell.Sample3D(
                    ctx.SphereX * scale, ctx.SphereY * scale, ctx.SphereZ * scale,
                    jitter, cn.DistanceMode);
                return port.Name switch
                {
                    "F2MinusF1" => MathF.Max(0f, f2 - f1),
                    "CellId" => CellularNoise.HashToUnitFloat(hash),
                    _ => f1,
                };
            }

            case BiomeValueNoiseNode vn:
            {
                float freq = MathF.Max(0.00001f, ResolvePropOrInput(vn, 0, vn.Frequency, in ctx, cache));
                int octaves = Math.Clamp((int)ResolvePropOrInput(vn, 1, vn.Octaves, in ctx, cache), 1, 12);
                var noise = new ValueNoise(ctx.Seed + vn.Seed + 41);
                return BiomeNoiseSampling.FbmValue(
                    noise,
                    BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                    octaves);
            }

            case BiomePerlinNoiseNode pn:
            {
                float freq = MathF.Max(0.00001f, ResolvePropOrInput(pn, 0, pn.Frequency, in ctx, cache));
                int octaves = Math.Clamp((int)ResolvePropOrInput(pn, 1, pn.Octaves, in ctx, cache), 1, 12);
                var noise = new PerlinNoise(ctx.Seed + pn.Seed + 43);
                return BiomeNoiseSampling.FbmPerlin(
                    noise,
                    BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                    octaves);
            }

            case BiomeWhiteNoiseNode wn:
            {
                float freq = MathF.Max(0.00001f, ResolvePropOrInput(wn, 0, wn.Frequency, in ctx, cache));
                var noise = new WhiteNoise(ctx.Seed + wn.Seed + 47);
                return BiomeNoiseSampling.White(
                    noise,
                    BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                    port.Name == "Signed");
            }

            case BiomePeriodicNoiseNode pr:
            {
                float freq = MathF.Max(0.00001f, ResolvePropOrInput(pr, 0, pr.Frequency, in ctx, cache));
                int period = Math.Clamp((int)ResolvePropOrInput(pr, 1, pr.Period, in ctx, cache), 1, 256);
                var noise = new PeriodicNoise(ctx.Seed + pr.Seed + 53);
                return BiomeNoiseSampling.Periodic(
                    noise,
                    BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                    period);
            }

            case BiomeCurlNoiseNode cu:
            {
                float freq = MathF.Max(0.00001f, ResolvePropOrInput(cu, 0, cu.Frequency, in ctx, cache));
                var noise = new CurlNoise(ctx.Seed + cu.Seed + 59);
                int outKind = port.Name switch
                {
                    "FlowY" => 1,
                    "FlowZ" => 2,
                    "Magnitude" => 3,
                    _ => 0,
                };
                return BiomeNoiseSampling.Curl(
                    noise,
                    BiomeNoiseSampling.SampleCoords(ctx.SphereX, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereY, freq),
                    BiomeNoiseSampling.SampleCoords(ctx.SphereZ, freq),
                    outKind);
            }

            case BiomeRemapNode rm:
            {
                float val = EvaluateInput(rm, 0, in ctx, cache);
                float inMin = ResolvePropOrInput(rm, 1, rm.InMin, in ctx, cache);
                float inMax = ResolvePropOrInput(rm, 2, rm.InMax, in ctx, cache);
                float outMin = ResolvePropOrInput(rm, 3, rm.OutMin, in ctx, cache);
                float outMax = ResolvePropOrInput(rm, 4, rm.OutMax, in ctx, cache);
                return CompiledScalarGraph.Remap(val, inMin, inMax, outMin, outMax, rm.ClampOutput);
            }

            case BiomeCurveNode cv:
            {
                float val = EvaluateInput(cv, 0, in ctx, cache);
                return CompiledScalarGraph.EvalCurve(val, CompiledScalarGraph.ParseCurveKind(cv.Mode), cv.Parameter);
            }

            case BiomeClampNode cl:
            {
                float val = EvaluateInput(cl, 0, in ctx, cache);
                float lo = ResolvePropOrInput(cl, 1, cl.Min, in ctx, cache);
                float hi = ResolvePropOrInput(cl, 2, cl.Max, in ctx, cache);
                if (hi < lo) (lo, hi) = (hi, lo);
                return Math.Clamp(val, lo, hi);
            }

            case BiomeInvertNode inv:
            {
                float val = EvaluateInput(inv, 0, in ctx, cache);
                return inv.SignedMode ? -val : (1f - val);
            }

            case BiomeSmoothstepNode ss:
            {
                float val = EvaluateInput(ss, 0, in ctx, cache);
                float e0 = ResolvePropOrInput(ss, 1, ss.Edge0, in ctx, cache);
                float e1 = ResolvePropOrInput(ss, 2, ss.Edge1, in ctx, cache);
                return CompiledScalarGraph.Smoothstep(e0, e1, val);
            }

            case BiomeHeightBandNode hb:
            {
                float alt = hb.Inputs[0].Connection != null
                    ? EvaluateInput(hb, 0, in ctx, cache)
                    : ctx.Altitude;
                return CompiledScalarGraph.EvalHeightBand(alt, hb.MinAltitude, hb.MaxAltitude, hb.Falloff);
            }

            case BiomeCurvatureSlopeNode sc:
            {
                if (sc.Inputs[0].Connection == null)
                    return 0f;
                float hC = EvaluateInput(sc, 0, in ctx, cache);
                float eps = Math.Clamp(sc.SampleRadius, 0.0005f, 0.25f);
                var dir = new SN.Vector3(ctx.SphereX, ctx.SphereY, ctx.SphereZ);
                dir = dir.LengthSquared() > 1e-12f ? SN.Vector3.Normalize(dir) : SN.Vector3.UnitX;
                var refUp = MathF.Abs(dir.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
                var t0 = SN.Vector3.Normalize(SN.Vector3.Cross(refUp, dir));
                var t1 = SN.Vector3.Cross(dir, t0);

                float baseAlt = ctx.Altitude;
                int baseSeed = ctx.Seed;
                float SampleAt(SN.Vector3 p)
                {
                    var sub = new BiomeEvalContext
                    {
                        Latitude = Math.Clamp(p.Y, -1f, 1f),
                        Longitude = MathF.Atan2(p.Z, p.X) / MathF.PI,
                        Altitude = baseAlt,
                        SphereX = p.X,
                        SphereY = p.Y,
                        SphereZ = p.Z,
                        Seed = baseSeed,
                    };
                    return EvaluatePort(sc.Inputs[0], in sub, new Dictionary<string, float>(16));
                }

                float hPx = SampleAt(SN.Vector3.Normalize(dir + t0 * eps));
                float hNx = SampleAt(SN.Vector3.Normalize(dir - t0 * eps));
                float hPy = SampleAt(SN.Vector3.Normalize(dir + t1 * eps));
                float hNy = SampleAt(SN.Vector3.Normalize(dir - t1 * eps));

                float inv2Eps = 1f / (2f * eps);
                float gx = (hPx - hNx) * inv2Eps;
                float gy = (hPy - hNy) * inv2Eps;
                float grad = MathF.Sqrt(gx * gx + gy * gy);
                float lap = (4f * hC - (hPx + hNx + hPy + hNy)) / MathF.Max(1e-6f, eps * eps);

                return port.Name switch
                {
                    "Convexity" => Math.Clamp(MathF.Max(0f, lap) * 0.001f * sc.CurvatureScale, 0f, 1f),
                    "Concavity" => Math.Clamp(MathF.Max(0f, -lap) * 0.001f * sc.CurvatureScale, 0f, 1f),
                    _ => Math.Clamp(MathF.Atan(grad * 0.02f * sc.SlopeScale) * (2f / MathF.PI), 0f, 1f),
                };
            }

            case BiomeGraphMergeNode gm:
            {
                int mode = CompiledScalarGraph.ParseMergeMode(gm.BlendMode);
                // Life, Scatter, and Atmosphere merges bundle independent 0..1 feature hints into
                // a single output port; summing them inflates LifeScale/ScatterScale/AtmosphereScale
                // proportionally to input count. Average them when BlendMode is the default "Add".
                if (mode == 0 && (string.Equals(gm.Channel, "Life", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(gm.Channel, "Scatter", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(gm.Channel, "Atmosphere", StringComparison.OrdinalIgnoreCase)))
                    mode = 1;
                int count = 0;
                float acc = mode == 4 ? 1f : (mode == 2 ? float.NegativeInfinity : (mode == 3 ? float.PositiveInfinity : 0f));
                for (int i = 0; i < gm.Inputs.Count; i++)
                {
                    if (gm.Inputs[i].Connection == null) continue;
                    float x = EvaluateInput(gm, i, in ctx, cache);
                    count++;
                    switch (mode)
                    {
                        case 2: if (x > acc) acc = x; break;
                        case 3: if (x < acc) acc = x; break;
                        case 4: acc *= x; break;
                        default: acc += x; break;
                    }
                }
                if (count == 0) return 0f;
                return mode == 1 ? acc / count : acc;
            }

            case BiomeMountainRangeNode mr:
            {
                float mask = Math.Clamp(ResolvePropOrInput(mr, 0, 1f, in ctx, cache), 0f, 1f);
                float hAmp = ResolvePropOrInput(mr, 1, mr.Height, in ctx, cache);
                var n = new SimplexNoise(ctx.Seed + mr.Seed + 13100);
                float freq = MathF.Max(0.0001f, mr.Frequency) * 1000f;
                float wx = ctx.SphereX * freq, wy = ctx.SphereY * freq, wz = ctx.SphereZ * freq;
                if (mr.WarpStrength > 1e-4f)
                {
                    float ws = mr.WarpStrength * 1.5f;
                    wx += n.Noise3D(wx * 0.5f + 5.2f, wy * 0.5f, wz * 0.5f) * ws;
                    wy += n.Noise3D(wx * 0.5f, wy * 0.5f + 9.1f, wz * 0.5f) * ws;
                    wz += n.Noise3D(wx * 0.5f, wy * 0.5f, wz * 0.5f + 3.7f) * ws;
                }
                int oct = Math.Clamp(mr.RidgeCount, 1, 8);
                float sum = 0f, amp = 1f, norm = 0f, fMul = 1f;
                for (int o = 0; o < oct; o++)
                {
                    float r = 1f - MathF.Abs(n.Noise3D(wx * fMul, wy * fMul, wz * fMul));
                    sum += r * r * amp;
                    norm += amp;
                    amp *= 0.5f;
                    fMul *= 2.1f;
                }
                float ridge = MathF.Pow(norm > 1e-6f ? Math.Clamp(sum / norm, 0f, 1f) : 0f, Math.Clamp(mr.Sharpness, 0.5f, 6f)) * mask;
                return port.Name == "RidgeMask" ? ridge : ridge * hAmp;
            }

            case BiomeCanyonNode cy:
            {
                float mask = Math.Clamp(ResolvePropOrInput(cy, 0, 1f, in ctx, cache), 0f, 1f);
                float depth = ResolvePropOrInput(cy, 1, cy.Depth, in ctx, cache);
                var n = new SimplexNoise(ctx.Seed + cy.Seed + 13200);
                float freq = MathF.Max(0.0001f, cy.Frequency) * 1000f;
                float wx = ctx.SphereX * freq, wy = ctx.SphereY * freq, wz = ctx.SphereZ * freq;
                if (cy.Meander > 1e-4f)
                {
                    float m = cy.Meander * 0.8f;
                    wx += n.Noise3D(wx * 0.6f + 13.1f, wy * 0.6f, wz * 0.6f) * m;
                    wy += n.Noise3D(wx * 0.6f, wy * 0.6f + 7.4f, wz * 0.6f) * m;
                    wz += n.Noise3D(wx * 0.6f, wy * 0.6f, wz * 0.6f + 19.3f) * m;
                }
                float dist = MathF.Abs(n.Noise3D(wx, wy, wz));
                float t = 1f - CompiledScalarGraph.Smoothstep(0f, MathF.Max(0.005f, cy.Width), dist);
                float wall = t > 0f ? MathF.Pow(t, 1f / Math.Clamp(cy.WallSteepness, 0.5f, 8f)) : 0f;
                if (cy.TerraceSteps > 1 && wall > 0.01f && wall < 0.99f)
                {
                    float st = MathF.Floor(wall * cy.TerraceSteps) / cy.TerraceSteps;
                    wall = wall * 0.45f + st * 0.55f;
                }
                wall *= mask;
                return port.Name == "CanyonMask" ? wall : -wall * depth;
            }

            case BiomePlateauNode pl:
            {
                float mask = Math.Clamp(ResolvePropOrInput(pl, 0, 1f, in ctx, cache), 0f, 1f);
                float hAmp = ResolvePropOrInput(pl, 1, pl.Height, in ctx, cache);
                var n = new SimplexNoise(ctx.Seed + pl.Seed + 13300);
                float freq = MathF.Max(0.0001f, pl.Frequency) * 1000f;
                float raw = n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq) * 0.5f + 0.5f;
                float rimHalf = 0.25f / Math.Clamp(pl.RimSteepness, 0.5f, 12f);
                float pMask = CompiledScalarGraph.Smoothstep(pl.Threshold - rimHalf, pl.Threshold + rimHalf, raw);
                float flat = Math.Clamp(pl.TopFlatness, 0f, 1f);
                float shaped = (pMask * flat + MathF.Pow(pMask, 1.5f) * (1f - flat)) * mask;
                return port.Name == "MesaTopMask" ? shaped : shaped * hAmp;
            }

            case BiomeTerraceNode tr:
            {
                float h = tr.Inputs[0].Connection != null ? EvaluateInput(tr, 0, in ctx, cache) : ctx.Altitude;
                float mask = Math.Clamp(ResolvePropOrInput(tr, 1, 1f, in ctx, cache), 0f, 1f);
                int steps = Math.Clamp(tr.StepCount, 2, 64);
                float band = CompiledScalarGraph.EvalHeightBand(h, tr.MinAltitude, tr.MaxAltitude, 0.05f);
                float s = h * steps;
                float fl = MathF.Floor(s);
                float fr = s - fl;
                float sharp = Math.Clamp(tr.Sharpness, 0f, 0.99f);
                float rs = sharp * 0.5f;
                float re = 1f - rs;
                float qFr = re > rs + 1e-4f ? CompiledScalarGraph.Smoothstep(rs, re, fr) : (fr >= 0.5f ? 1f : 0f);
                float quant = (fl + qFr) / steps;
                return h + (quant - h) * Math.Clamp(tr.Strength, 0f, 1f) * band * mask;
            }

            case BiomeArchipelagoNode ar:
            {
                float mask = Math.Clamp(ResolvePropOrInput(ar, 0, 1f, in ctx, cache), 0f, 1f);
                var n = new SimplexNoise(ctx.Seed + ar.Seed + 13400);
                float freq = MathF.Max(0.0005f, ar.IslandScale) * 1000f;
                float raw = n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq) * 0.5f + 0.5f;
                float thresh = 1f - Math.Clamp(ar.Density, 0.05f, 0.95f);
                float isl = CompiledScalarGraph.Smoothstep(thresh - 0.06f, thresh + 0.14f, raw) * mask;
                float atoll = Math.Clamp(ar.AtollRingBias, 0f, 1f);
                float profile = isl;
                if (atoll > 0.01f && isl > 0.55f)
                {
                    float center = CompiledScalarGraph.Smoothstep(0.58f, 0.92f, isl);
                    profile = isl * (1f - center * atoll * 0.65f);
                }
                return port.Name == "HeightDelta" ? profile * ar.MaxHeight : isl;
            }

            case BiomeSandDunesNode sd:
            {
                float mask = Math.Clamp(ResolvePropOrInput(sd, 0, 1f, in ctx, cache), 0f, 1f);
                var n = new SimplexNoise(ctx.Seed + sd.Seed + 13500);
                float waveFreq = 1f / MathF.Max(0.002f, sd.Wavelength);
                float rad = sd.WindDirectionDeg * (MathF.PI / 180f);
                float phase = (ctx.SphereX * MathF.Cos(rad) + ctx.SphereZ * MathF.Sin(rad)) * waveFreq
                              + n.Noise3D(ctx.SphereX * 14f, ctx.SphereY * 14f, ctx.SphereZ * 14f) * 1.4f;
                float f = phase - MathF.Floor(phase);
                float asym = Math.Clamp(sd.Asymmetry, 0.1f, 0.9f);
                float dune = f < asym ? (f / asym) : (1f - (f - asym) / (1f - asym));
                dune = dune * dune * (3f - 2f * dune);
                return (dune * 2f - 1f) * sd.Amplitude * mask;
            }

            case BiomeGlacierNode gl:
            {
                float temp = ResolvePropOrInput(gl, 0, 0.2f, in ctx, cache);
                float mask = Math.Clamp(ResolvePropOrInput(gl, 1, 1f, in ctx, cache), 0f, 1f);
                var n = new SimplexNoise(ctx.Seed + gl.Seed + 13600);
                float latMask = CompiledScalarGraph.Smoothstep(gl.MinLatitude - 0.08f, gl.MinLatitude + 0.08f, MathF.Abs(ctx.Latitude));
                float coldMask = CompiledScalarGraph.Smoothstep(0.45f, 0.15f, temp);
                float env = MathF.Max(latMask, coldMask * gl.IceBias) * mask;
                float freq = MathF.Max(0.0002f, gl.Frequency) * 1000f;
                float d = MathF.Abs(n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq));
                float u = 1f - CompiledScalarGraph.Smoothstep(0f, MathF.Max(0.005f, gl.Width), d);
                return -(u * u) * gl.Depth * env;
            }

            case BiomeTectonicPlatesNode tp:
            {
                float freqMul = MathF.Max(0.05f, ResolvePropOrInput(tp, 0, 1f, in ctx, cache));
                var cell = new CellularNoise(ctx.Seed + tp.Seed + 13700);
                float scale = MathF.Sqrt(Math.Clamp(tp.PlateCount, 2, 128)) * 0.65f * freqMul;
                var (f1, f2, hash) = cell.Sample3D(
                    ctx.SphereX * scale, ctx.SphereY * scale, ctx.SphereZ * scale,
                    Math.Clamp(tp.Jitter, 0f, 1f), CellularDistanceMode.Euclidean);
                float edge = MathF.Max(0f, f2 - f1);
                float bMask = 1f - CompiledScalarGraph.Smoothstep(0f, MathF.Max(0.005f, tp.BoundaryWidth), edge);
                float plateId = CellularNoise.HashToUnitFloat(hash);
                if (port.Name == "BoundaryMask") return bMask;
                if (port.Name == "PlateId") return plateId;
                float sign = (hash & 1) == 0 ? 1f : -1f;
                float boundaryDelta = sign > 0f ? bMask * tp.UpliftHeight : -bMask * tp.TrenchDepth;
                return boundaryDelta + (plateId - 0.5f) * 12f;
            }

            // ──  Hydrology, Subterranean Caves & Hazards ──
            case BiomeWaterfallSpringNode ws:
            {
                float mask = Math.Clamp(ResolvePropOrInput(ws, 0, 1f, in ctx, cache), 0f, 1f);
                float altEnv = Smoothstep(ws.MinAltitude - 0.08f, ws.MinAltitude + 0.08f, ctx.Altitude);
                var n = new SimplexNoise(ctx.Seed + ws.Seed + 14100);
                float v = n.Noise3D(ctx.SphereX * 14f, ctx.SphereY * 14f, ctx.SphereZ * 14f) * 0.5f + 0.5f;
                float flow = Smoothstep(1f - Math.Clamp(ws.SpringDensity, 0.05f, 0.95f), 1f, v) * altEnv * mask;
                return flow;
            }

            case BiomeGeyserNode gy:
            {
                float mask = Math.Clamp(ResolvePropOrInput(gy, 0, 1f, in ctx, cache), 0f, 1f);
                var n = new SimplexNoise(ctx.Seed + gy.Seed + 14200);
                float v = n.Noise3D(ctx.SphereX * 18f, ctx.SphereY * 18f, ctx.SphereZ * 18f) * 0.5f + 0.5f;
                float thresh = 1f - Math.Clamp(gy.Density * 0.6f, 0.02f, 0.85f);
                return Smoothstep(thresh, thresh + 0.12f, v) * mask;
            }

            case BiomeLavaRiverNode lr:
            {
                float mask = Math.Clamp(ResolvePropOrInput(lr, 0, 1f, in ctx, cache), 0f, 1f);
                float width = MathF.Max(0.002f, ResolvePropOrInput(lr, 1, lr.Width, in ctx, cache));
                var n = new SimplexNoise(ctx.Seed + lr.Seed + 14300);
                float freq = MathF.Max(0.0002f, lr.Frequency) * 1000f;
                float n1 = n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq);
                float n2 = n.Noise3D(ctx.SphereX * freq * 1.9f + 21.3f, ctx.SphereY * freq * 1.9f + 41.7f, ctx.SphereZ * freq * 1.9f + 9.2f);
                float line = MathF.Abs(n1 + n2 * Math.Clamp(lr.Meander, 0f, 2f));
                return (1f - Math.Clamp(line / width, 0f, 1f)) * mask;
            }

            case BiomeCoralReefNode cr:
            {
                float mask = Math.Clamp(ResolvePropOrInput(cr, 1, 1f, in ctx, cache), 0f, 1f);
                return Math.Clamp(cr.CoralDensity * mask, 0f, 1f);
            }

            case BiomeCaveBiomeNode cb:
            {
                float baseCave = ResolvePropOrInput(cb, 0, 0.5f, in ctx, cache);
                float mask = Math.Clamp(ResolvePropOrInput(cb, 1, 1f, in ctx, cache), 0f, 1f);
                return Math.Clamp(baseCave * (0.5f + cb.Openness * 0.8f) * mask, 0f, 1f);
            }

            // ──  Ecosystem, POI, Visual, Physics & Audio ──
            case BiomeEcotoneNode ec:
            {
                float mask = Math.Clamp(ResolvePropOrInput(ec, 0, 1f, in ctx, cache), 0f, 1f);
                return Math.Clamp(ec.TransitionWidth * mask, 0f, 1f);
            }

            case BiomeLandmarkPoiNode poi:
            {
                float mask = Math.Clamp(ResolvePropOrInput(poi, 0, 1f, in ctx, cache), 0f, 1f);
                return mask;
            }

            case BiomeClearingNode cl:
            {
                float mask = Math.Clamp(ResolvePropOrInput(cl, 0, 1f, in ctx, cache), 0f, 1f);
                var n = new SimplexNoise(ctx.Seed + cl.Seed + 14600);
                float freq = MathF.Max(0.001f, cl.Frequency) * 1000f;
                float v = n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq) * 0.5f + 0.5f;
                float thresh = 1f - Math.Clamp(cl.ClearingSize, 0.05f, 0.95f);
                float soft = MathF.Max(0.01f, cl.EdgeSoftness);
                return Smoothstep(thresh - soft, thresh + soft, v) * mask;
            }

            case BiomeSnowDriftNode sn:
            {
                float temp = ResolvePropOrInput(sn, 0, 0.25f, in ctx, cache);
                float slope = ResolvePropOrInput(sn, 1, 0.2f, in ctx, cache);
                float altMask = Smoothstep(sn.SnowLineAltitude - 0.06f, sn.SnowLineAltitude + 0.06f, ctx.Altitude);
                float maxSlopeRad = Math.Clamp(sn.MaxSlopeDeg, 1f, 89f) * (MathF.PI / 180f);
                float slopeMask = 1f - Smoothstep(maxSlopeRad * 0.7f, maxSlopeRad, slope);
                float coldMask = Smoothstep(0.55f, 0.2f, temp);
                float sMask = altMask * slopeMask * MathF.Max(coldMask, 0.35f);
                if (port.Name == "SnowMask") return sMask;
                var n = new SimplexNoise(ctx.Seed + sn.Seed + 14700);
                float freq = MathF.Max(0.001f, sn.Frequency) * 1000f;
                float drift = n.Noise3D(ctx.SphereX * freq, ctx.SphereY * freq, ctx.SphereZ * freq) * 0.5f + 0.5f;
                return drift * sn.DriftDepth * sMask;
            }

            case BiomePlanetaryRingsNode pr:
            {
                float mask = Math.Clamp(ResolvePropOrInput(pr, 0, 1f, in ctx, cache), 0f, 1f);
                return Math.Clamp(pr.Opacity * mask, 0f, 1f);
            }

            case BiomeAuroraNode au:
            {
                float latMask = Smoothstep(au.MinLatitude - 0.06f, au.MinLatitude + 0.06f, MathF.Abs(ctx.Latitude));
                return Math.Clamp(au.Intensity * latMask, 0f, 1f);
            }

            case BiomePlanetPhysicsNode pp:
            {
                float mask = Math.Clamp(ResolvePropOrInput(pp, 0, 1f, in ctx, cache), 0f, 1f);
                return pp.SurfaceGravity * mask;
            }

            case BiomeAmbientSoundscapeNode amb:
            {
                float mask = Math.Clamp(ResolvePropOrInput(amb, 0, 1f, in ctx, cache), 0f, 1f);
                return Math.Clamp(amb.Volume * mask, 0f, 1f);
            }

            default:
                if (port.DefaultValue.Length > 0)
                    return port.DefaultValue[0];
                return 0f;
        }
    }

    static float ResolvePropOrInput(BiomeNode node, int inputIndex, float prop, in BiomeEvalContext ctx, Dictionary<string, float> cache)
    {
        if (inputIndex < node.Inputs.Count && node.Inputs[inputIndex].Connection != null)
            return EvaluateInput(node, inputIndex, in ctx, cache);
        return prop;
    }

    static float Smoothstep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-6f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    static float Remap(float v, float inMin, float inMax, float outMin, float outMax)
    {
        float t = (v - inMin) / MathF.Max(1e-6f, inMax - inMin);
        return outMin + t * (outMax - outMin);
    }
}
