using System;
using System.Collections.Generic;
using Game_Engine.Core.Rendering;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>What a mining call took out of an asteroid.</summary>
public readonly struct AsteroidMineResult
{
    public AsteroidMineResult(string oreId, int amount, int remaining, bool asteroidDepleted)
    {
        OreId = oreId ?? "";
        Amount = amount;
        Remaining = remaining;
        AsteroidDepleted = asteroidDepleted;
    }

    public string OreId { get; }
    /// <summary>Units actually removed. Zero when nothing was mined.</summary>
    public int Amount { get; }
    /// <summary>Units of that ore still in the asteroid.</summary>
    public int Remaining { get; }
    public bool AsteroidDepleted { get; }
    public bool MinedAnything => Amount > 0;
}

/// <summary>
/// Rock with a base texture and any number of ore textures painted on top.
/// Game scripts mine it with <see cref="TryMine"/>, <see cref="TryMineAt"/>, or <see cref="Mine"/>.
/// </summary>
[ComponentCategory("Environment")]
[Require(typeof(MeshFilter), typeof(MeshRenderer), typeof(SphereCollider))]
public sealed class Asteroid : Behavior
{
    static readonly List<Asteroid> s_active = new();

    /// <summary>
    /// While a scene is instantiating, skip mesh and composite work so a 480-rock field
    /// does not freeze the editor. <see cref="RefreshAll"/> finishes appearance over later frames.
    /// </summary>
    internal static bool DeferAppearanceUntilDraw;

    /// <summary>Milliseconds of mesh/composite work allowed in one <see cref="RefreshAll"/>.</summary>
    internal static float AppearanceBudgetMs = 6f;

    [Persist, AssetPath(AssetPathKind.Image)] public string BaseTexture { get; set; } = "";
    [Persist] public List<AsteroidOre> Ores { get; set; } = new();
    [Persist] public float Radius { get; set; } = 2f;
    [Persist] public int Seed { get; set; } = 1;
    [Persist] public float Roughness { get; set; } = 0.85f;
    /// <summary>Build the lumpy rock mesh when the Mesh Filter has no model path.</summary>
    [Persist] public bool GenerateShape { get; set; } = true;
    [Persist] public bool DestroyWhenDepleted { get; set; }

    /// <summary>Raised after ore is removed. The result names the ore and the amount taken.</summary>
    public event Action<Asteroid, AsteroidMineResult>? Mined;

    int _appearanceHash = int.MinValue;
    int _shapeHash = int.MinValue;
    Mesh? _fittedMesh;
    int _fittedVersion = int.MinValue;
    float _fittedRadius = float.NaN;
    float _fittedExtent = float.NaN;
    Texture2D? _surface;

    public bool IsDepleted
    {
        get
        {
            for (int i = 0; i < Ores.Count; i++)
                if (Ores[i] != null && Ores[i].Amount > 0) return false;
            return true;
        }
    }

    public override void OnEnable()
    {
        base.OnEnable();
        if (!s_active.Contains(this))
            s_active.Add(this);
        if (DeferAppearanceUntilDraw)
            RefreshCollider();
        else
            EnsureAppearance();
    }

    public override void OnDisable()
    {
        s_active.Remove(this);
        base.OnDisable();
    }

    /// <summary>Rebuild meshes and composites whose inspector values changed. Called before the scene draw.</summary>
    public static void RefreshAll()
    {
        var pending = new List<Asteroid>();
        for (int i = s_active.Count - 1; i >= 0; i--)
        {
            var asteroid = s_active[i];
            if (asteroid == null || !asteroid.IsActiveAndEnabled)
            {
                s_active.RemoveAt(i);
                continue;
            }
            if (asteroid.NeedsAppearance())
                pending.Add(asteroid);
        }
        if (pending.Count == 0) return;

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        float budget = MathF.Max(0f, AppearanceBudgetMs);

        // Mesh vertices are independent per rock. Build a small batch, then assign on this thread
        // so the first scene frame is not spent meshing the whole field.
        if (pending.Count >= 8)
        {
            var jobs = new List<(Asteroid Rock, float Radius, int Seed)>();
            for (int i = 0; i < pending.Count; i++)
            {
                var rock = pending[i];
                if (rock.NeedsProceduralShape(out float radius, out int seed))
                    jobs.Add((rock, radius, seed));
                else
                    rock.FitCollider();
            }
            int built = 0;
            while (built < jobs.Count)
            {
                int batch = Math.Min(8, jobs.Count - built);
                var meshes = new Mesh[batch];
                int offset = built;
                System.Threading.Tasks.Parallel.For(0, batch, i =>
                    meshes[i] = AsteroidSurface.CreateMesh(jobs[offset + i].Radius, jobs[offset + i].Seed));
                for (int i = 0; i < batch; i++)
                    jobs[offset + i].Rock.ApplyProceduralShape(meshes[i]);
                built += batch;
                if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budget)
                    break;
            }
        }

        for (int i = 0; i < pending.Count; i++)
        {
            pending[i].EnsureAppearance();
            double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (elapsed >= budget)
                break;
        }
    }

    bool NeedsAppearance()
    {
        if (gameObject == null) return false;
        EnsureRequiredComponents();
        int shape = HashCode.Combine(Seed, Radius, GenerateShape);
        if (GenerateShape && string.IsNullOrWhiteSpace(gameObject.GetComponent<MeshFilter>()?.ModelPath)
            && (shape != _shapeHash || gameObject.GetComponent<MeshFilter>()?.Mesh == null))
            return true;
        return AppearanceHash() != _appearanceHash;
    }

    public int GetAmount(string oreId)
    {
        var ore = FindOre(oreId);
        return ore?.Amount ?? 0;
    }

    /// <summary>Take up to <paramref name="amount"/> of one ore. Returns the units removed.</summary>
    public int TryMine(string oreId, int amount)
        => MineOre(FindOre(oreId), amount).Amount;

    /// <summary>
    /// Mine the ore under a point in this asteroid's local space.
    /// If that spot is bare rock, nothing is taken.
    /// </summary>
    public AsteroidMineResult TryMineAt(SN.Vector3 localPoint, int amount)
    {
        AsteroidSurface.DirectionToUv(localPoint, out float u, out float v);
        AsteroidOre? best = null;
        float bestMask = 0.08f;
        for (int i = 0; i < Ores.Count; i++)
        {
            var ore = Ores[i];
            if (ore == null || ore.Amount <= 0) continue;
            float fill = ore.MaxAmount > 0 ? Math.Clamp(ore.Amount / (float)ore.MaxAmount, 0f, 1f) : 1f;
            float mask = AsteroidSurface.OreMask(u, v, Seed, i, ore.Coverage * fill);
            if (mask > bestMask)
            {
                bestMask = mask;
                best = ore;
            }
        }
        return MineOre(best, amount);
    }

    /// <summary>
    /// Mine the ore under a world-space point, such as <c>RaycastHit.Point</c>.
    /// Bare rock takes nothing.
    /// </summary>
    public AsteroidMineResult TryMineWorld(SN.Vector3 worldPoint, int amount)
    {
        var local = gameObject?.Transform.InverseTransformPoint(worldPoint) ?? worldPoint;
        return TryMineAt(local, amount);
    }

    /// <summary>Mine the ore that still has the most units. Use this when the hit spot does not matter.</summary>
    public AsteroidMineResult Mine(int amount)
    {
        AsteroidOre? best = null;
        for (int i = 0; i < Ores.Count; i++)
        {
            var ore = Ores[i];
            if (ore == null || ore.Amount <= 0) continue;
            if (best == null || ore.Amount > best.Amount)
                best = ore;
        }
        return MineOre(best, amount);
    }

    public void EnsureAppearance()
    {
        if (gameObject == null) return;
        EnsureShape();
        int hash = AppearanceHash();
        if (hash == _appearanceHash) return;
        _appearanceHash = hash;
        ApplyComposite();
    }

    AsteroidMineResult MineOre(AsteroidOre? ore, int amount)
    {
        if (ore == null || amount <= 0 || ore.Amount <= 0)
            return new AsteroidMineResult(ore?.OreId ?? "", 0, ore?.Amount ?? 0, IsDepleted);

        int taken = Math.Min(amount, ore.Amount);
        ore.Amount -= taken;
        _appearanceHash = int.MinValue;
        EnsureAppearance();

        bool depleted = IsDepleted;
        var result = new AsteroidMineResult(ore.OreId ?? "", taken, ore.Amount, depleted);
        Mined?.Invoke(this, result);
        if (depleted && DestroyWhenDepleted)
            gameObject?.RemoveFromParent();
        return result;
    }

    AsteroidOre? FindOre(string oreId)
    {
        if (string.IsNullOrWhiteSpace(oreId)) return null;
        for (int i = 0; i < Ores.Count; i++)
        {
            var ore = Ores[i];
            if (ore != null && string.Equals(ore.OreId, oreId, StringComparison.OrdinalIgnoreCase))
                return ore;
        }
        return null;
    }

    void EnsureShape()
    {
        if (!NeedsProceduralShape(out float radius, out int seed))
        {
            FitCollider();
            return;
        }
        ApplyProceduralShape(AsteroidSurface.CreateMesh(radius, seed));
    }

    bool NeedsProceduralShape(out float radius, out int seed)
    {
        radius = Radius;
        seed = Seed;
        var filter = gameObject?.GetComponent<MeshFilter>();
        if (filter == null) return false;
        if (!GenerateShape || !string.IsNullOrWhiteSpace(filter.ModelPath))
            return false;
        int hash = HashCode.Combine(Seed, Radius, GenerateShape);
        return hash != _shapeHash || filter.Mesh == null;
    }

    void ApplyProceduralShape(Mesh mesh)
    {
        var filter = gameObject?.GetComponent<MeshFilter>();
        if (filter == null) return;
        _shapeHash = HashCode.Combine(Seed, Radius, GenerateShape);
        filter.Mesh = mesh;
        FitCollider();
    }

    /// <summary>Fit the sphere to the current radius until the unique rock mesh exists.</summary>
    internal void RefreshCollider() => FitCollider();

    void FitCollider()
    {
        var sphere = gameObject?.GetComponent<SphereCollider>();
        if (sphere == null) return;
        var filter = gameObject?.GetComponent<MeshFilter>();
        var mesh = filter?.Mesh;
        // The default cube is not the rock. Until the procedural mesh lands, collide with Radius
        // so a deferred field is still hittable after scene load.
        if (GenerateShape && string.IsNullOrWhiteSpace(filter?.ModelPath)
            && _shapeHash != HashCode.Combine(Seed, Radius, GenerateShape))
            mesh = null;
        // RefreshAll runs before every scene pass. The rock mesh only changes when the
        // shape is rebuilt, so rescanning every vertex on each pass was the play-mode cost.
        if (mesh == _fittedMesh
            && (mesh == null || mesh.GeometryVersion == _fittedVersion)
            && _fittedRadius == Radius
            && sphere.Radius == _fittedExtent)
            return;

        float extent = MathF.Max(0.05f, Radius);
        if (mesh?.Vertices != null)
        {
            var verts = mesh.Vertices;
            for (int i = 0; i < verts.Length; i++)
                extent = MathF.Max(extent, verts[i].Length());
        }
        _fittedMesh = mesh;
        _fittedVersion = mesh?.GeometryVersion ?? int.MinValue;
        _fittedRadius = Radius;
        _fittedExtent = extent;
        sphere.Radius = extent;
    }

    void ApplyComposite()
    {
        var renderer = gameObject?.GetComponent<MeshRenderer>();
        if (renderer == null) return;

        Texture2D? baseTex = LoadTexture(BaseTexture);
        var oreTex = new Texture2D?[Ores.Count];
        for (int i = 0; i < Ores.Count; i++)
            oreTex[i] = LoadTexture(Ores[i]?.TexturePath);

        var composite = AsteroidSurface.Composite(baseTex, Ores, oreTex, Seed);
        if (_surface != null && _surface.Width == composite.Width && _surface.Height == composite.Height
            && _surface.Rgba.Length == composite.Rgba.Length)
            _surface.ReplacePixels(composite.Rgba);
        else
            _surface = composite;

        var mat = renderer.Material ?? new Material();
        float roughJitter = (AsteroidSurface.Family(Seed) - 2) * 0.04f;
        mat.Roughness = Math.Clamp(Roughness + roughJitter, 0.04f, 1f);
        mat.Metallic = 0f;
        mat.Transparent = false;
        mat.Textures.Clear();
        mat.Textures.Add(new RuntimeTexSlot
        {
            Texture = _surface,
            Usage = "Albedo",
        });
        renderer.Material = mat;
    }

    static Texture2D? LoadTexture(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Texture2D.FromFile(path); }
        catch { return null; }
    }

    int AppearanceHash()
    {
        var hash = new HashCode();
        hash.Add(BaseTexture);
        hash.Add(Seed);
        hash.Add(Roughness);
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
