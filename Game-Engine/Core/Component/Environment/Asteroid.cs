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
        for (int i = s_active.Count - 1; i >= 0; i--)
        {
            var asteroid = s_active[i];
            if (asteroid == null || !asteroid.IsActiveAndEnabled)
            {
                s_active.RemoveAt(i);
                continue;
            }
            asteroid.EnsureAppearance();
        }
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
        var filter = gameObject?.GetComponent<MeshFilter>();
        if (filter == null) return;
        if (!GenerateShape || !string.IsNullOrWhiteSpace(filter.ModelPath))
        {
            FitCollider();
            return;
        }

        int hash = HashCode.Combine(Seed, Radius, GenerateShape);
        if (hash == _shapeHash && filter.Mesh != null)
        {
            FitCollider();
            return;
        }
        _shapeHash = hash;
        filter.Mesh = AsteroidSurface.CreateMesh(Radius, Seed);
        FitCollider();
    }

    void FitCollider()
    {
        var sphere = gameObject?.GetComponent<SphereCollider>();
        if (sphere == null) return;
        var mesh = gameObject?.GetComponent<MeshFilter>()?.Mesh;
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
