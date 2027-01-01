using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Spawns a cluster of <see cref="Asteroid"/> objects. Spawned rocks are runtime-only
/// and are not saved into the scene.
/// </summary>
[ComponentCategory("Environment")]
public sealed class AsteroidField : Behavior
{
    static readonly List<AsteroidField> s_active = new();

    [Persist] public int Count { get; set; } = 48;
    [Persist] public float FieldRadius { get; set; } = 80f;
    [Persist] public float MinRadius { get; set; } = 0.35f;
    [Persist] public float MaxRadius { get; set; } = 16f;
    [Persist] public int Seed { get; set; } = 1;
    [Persist, AssetPath(AssetPathKind.Image)] public string BaseTexture { get; set; } = "";
    [Persist] public List<AsteroidOre> Ores { get; set; } = new();

    /// <summary>Inspector edits wait this long after the last change before the field remeshes.</summary>
    public const int RebuildDelayMs = 15000;

    internal static Func<long> ClockMs = static () => Environment.TickCount64;

    int _spawnHash = int.MinValue;
    int _pendingHash = int.MinValue;
    long _dirtyAtMs;

    public override void OnEnable()
    {
        base.OnEnable();
        if (!s_active.Contains(this))
            s_active.Add(this);
        if (!Asteroid.DeferAppearanceUntilDraw)
            EnsureSpawned();
    }

    public override void OnDisable()
    {
        s_active.Remove(this);
        base.OnDisable();
    }

    public static void RefreshAll()
    {
        for (int i = s_active.Count - 1; i >= 0; i--)
        {
            var field = s_active[i];
            if (field == null || !field.IsActiveAndEnabled)
            {
                s_active.RemoveAt(i);
                continue;
            }
            field.EnsureSpawned();
        }
    }

    /// <summary>Remove spawned asteroids and create the field again from the current settings.</summary>
    public void Respawn()
    {
        _spawnHash = int.MinValue;
        _pendingHash = int.MinValue;
        _dirtyAtMs = 0;
        EnsureSpawned();
    }

    public void EnsureSpawned()
    {
        if (gameObject == null) return;
        int hash = SpawnHash();
        int want = Math.Clamp(Count, 0, 512);
        if (hash == _spawnHash && CountSpawned() == want)
        {
            _pendingHash = hash;
            _dirtyAtMs = 0;
            return;
        }

        // First build, or an empty field, shows immediately. Later inspector edits wait
        // so typing a radius does not remesh the whole field on every digit.
        bool firstBuild = _spawnHash == int.MinValue || CountSpawned() == 0;
        if (!firstBuild)
        {
            long now = ClockMs();
            if (hash != _pendingHash || _dirtyAtMs == 0)
            {
                _pendingHash = hash;
                _dirtyAtMs = now;
                return;
            }
            if (now - _dirtyAtMs < RebuildDelayMs)
                return;
        }

        _spawnHash = hash;
        _pendingHash = hash;
        _dirtyAtMs = 0;
        ClearSpawned();
        Spawn();
    }

    void Spawn()
    {
        int count = Math.Clamp(Count, 0, 512);
        float field = MathF.Max(1f, FieldRadius);
        float minR = MathF.Max(0.15f, MathF.Min(MinRadius, MaxRadius));
        float maxR = MathF.Max(minR, MaxRadius);
        var rng = new Random(Seed);
        var placed = new List<(SN.Vector3 Pos, float Radius)>(count);

        for (int i = 0; i < count; i++)
        {
            float radius = SampleRadius(rng, minR, maxR);
            var pos = SamplePosition(rng, field, radius, placed);
            placed.Add((pos, radius));

            var rock = new GameObject("Asteroid " + (i + 1)) { IsRuntimeGenerated = true };
            rock.Transform.Position = new Game_Engine.Core.Vector3(pos.X, pos.Y, pos.Z);
            rock.Transform.Rotation = new Game_Engine.Core.Vector3(
                (float)rng.NextDouble() * 360f,
                (float)rng.NextDouble() * 360f,
                (float)rng.NextDouble() * 360f);
            gameObject!.AddChild(rock);

            var asteroid = rock.AddBehavior<Asteroid>();
            asteroid.BaseTexture = BaseTexture;
            asteroid.Seed = Seed + i * 17 + rng.Next(0, 997);
            asteroid.Radius = radius;
            asteroid.Ores = CloneOres();
            if (Asteroid.DeferAppearanceUntilDraw)
                asteroid.RefreshCollider();
            else
                asteroid.EnsureAppearance();
        }
    }

    /// <summary>Most rocks stay small. A few reach the large end of the range.</summary>
    static float SampleRadius(Random rng, float minR, float maxR)
    {
        float u = (float)rng.NextDouble();
        float t = MathF.Pow(u, 2.4f);
        if (rng.NextDouble() < 0.08)
            t = 0.72f + 0.28f * (float)rng.NextDouble();
        return minR + (maxR - minR) * t;
    }

    static SN.Vector3 SamplePosition(Random rng, float field, float radius, List<(SN.Vector3 Pos, float Radius)> placed)
    {
        SN.Vector3 best = SN.Vector3.Zero;
        float bestGap = float.NegativeInfinity;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            float yaw = (float)rng.NextDouble() * MathF.Tau;
            float pitch = MathF.Asin(Math.Clamp((float)rng.NextDouble() * 2f - 1f, -1f, 1f));
            float dist = field * (0.12f + 0.88f * (float)rng.NextDouble());
            var pos = new SN.Vector3(
                MathF.Cos(yaw) * MathF.Cos(pitch) * dist,
                MathF.Sin(pitch) * dist,
                MathF.Sin(yaw) * MathF.Cos(pitch) * dist);

            float gap = float.PositiveInfinity;
            for (int i = 0; i < placed.Count; i++)
            {
                float need = (radius + placed[i].Radius) * 1.15f;
                float d = (pos - placed[i].Pos).Length() - need;
                if (d < gap) gap = d;
            }
            if (placed.Count == 0 || gap >= 0f)
                return pos;
            if (gap > bestGap)
            {
                bestGap = gap;
                best = pos;
            }
        }
        return best;
    }

    List<AsteroidOre> CloneOres()
    {
        var list = new List<AsteroidOre>(Ores.Count);
        for (int i = 0; i < Ores.Count; i++)
            if (Ores[i] != null)
                list.Add(Ores[i].Clone());
        return list;
    }

    void ClearSpawned()
    {
        if (gameObject == null) return;
        for (int i = gameObject.Children.Count - 1; i >= 0; i--)
        {
            var child = gameObject.Children[i];
            if (child.IsRuntimeGenerated && child.GetComponent<Asteroid>() != null)
                GameObject.Destroy(child);
        }
    }

    int CountSpawned()
    {
        if (gameObject == null) return 0;
        int n = 0;
        for (int i = 0; i < gameObject.Children.Count; i++)
        {
            var child = gameObject.Children[i];
            if (child.IsRuntimeGenerated && child.GetComponent<Asteroid>() != null)
                n++;
        }
        return n;
    }

    int SpawnHash()
    {
        var hash = new HashCode();
        hash.Add(Count);
        hash.Add(FieldRadius);
        hash.Add(MinRadius);
        hash.Add(MaxRadius);
        hash.Add(Seed);
        hash.Add(BaseTexture);
        for (int i = 0; i < Ores.Count; i++)
        {
            var ore = Ores[i];
            if (ore == null) continue;
            hash.Add(ore.OreId);
            hash.Add(ore.TexturePath);
            hash.Add(ore.Amount);
            hash.Add(ore.MaxAmount);
            hash.Add(ore.Coverage);
        }
        return hash.ToHashCode();
    }
}
