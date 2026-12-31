#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Component;
using Game_Engine.Core.Importers;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>Archetype presets for quickly creating planets with cohesive atmosphere, water, and biome defaults.</summary>
public enum PlanetArchetype
{
    TemperateOcean,
    DesertWorld,
    FrozenTundra,
    VolcanicWorld,
    AlienViolet,
    RingedGiant,
    RockyMoon
}

/// <summary>Whole-system starter templates for the Solar System Creator.</summary>
public enum SolarSystemPreset
{
    EarthAndMoon,
    BinaryHorizon,
    AlienNebula,
    InnerSystemFourWorlds
}

/// <summary>
/// Pure engine-side builder & scene queries for the Solar System Creator.
/// Keeps scene mutation, planet creation, orbital placement, biome graph creation,
/// and scene-object surface alignment cleanly testable outside Avalonia UI.
/// </summary>
public static class SolarSystemBuilder
{
    public sealed class PlanetCreateOptions
    {
        public string Name { get; set; } = "New Planet";
        public PlanetArchetype Archetype { get; set; } = PlanetArchetype.TemperateOcean;
        public float Radius { get; set; } = 1000f;
        public int Seed { get; set; } = 42;
        public SN.Vector3 WorldPosition { get; set; } = SN.Vector3.Zero;
        public string BiomeGraphPath { get; set; } = "";
        public bool AddAtmosphere { get; set; } = true;
        public bool AddWeather { get; set; } = true;
        public bool AddVegetation { get; set; } = true;
        public bool AddCollider { get; set; } = true;
        public bool AddLifeStreaming { get; set; } = true;
        public bool AddPlayerSpawner { get; set; } = false;
        public bool EnableRings { get; set; } = false;
        public bool EnableAurora { get; set; } = false;
        public bool EnableWater { get; set; } = true;
        public bool EnableCaves { get; set; } = true;
        public GameObject? Parent { get; set; }
    }

    public sealed class SolarSystemSnapshot
    {
        public List<GameObject> Stars { get; } = new();
        public List<GameObject> Planets { get; } = new();
        public List<GameObject> AsteroidBelts { get; } = new();
        public List<GameObject> Cameras { get; } = new();
        public List<GameObject> Spawners { get; } = new();
        public GameObject? SkyboxObject { get; set; }
    }

    /// <summary>Walk the active scene graph and classify all solar-system-relevant objects.</summary>
    public static SolarSystemSnapshot ScanScene()
    {
        var snap = new SolarSystemSnapshot();
        void Walk(GameObject go)
        {
            if (go == null || go.IsRuntimeGenerated) return;
            bool hasPlanet = false, hasBelt = false, hasLight = false, hasCam = false, hasSpawner = false, hasSky = false;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
            {
                switch (behaviors[i])
                {
                    case PlanetTerrain: hasPlanet = true; break;
                    case AsteroidField: hasBelt = true; break;
                    case Light: hasLight = true; break;
                    case Camera: hasCam = true; break;
                    case PlanetPlayerSpawner: hasSpawner = true; break;
                    case Skybox: hasSky = true; break;
                }
            }
            if (hasPlanet) snap.Planets.Add(go);
            if (hasBelt) snap.AsteroidBelts.Add(go);
            if (hasLight && !hasPlanet) snap.Stars.Add(go);
            if (hasCam) snap.Cameras.Add(go);
            if (hasSpawner) snap.Spawners.Add(go);
            if (hasSky && snap.SkyboxObject == null) snap.SkyboxObject = go;

            for (int i = 0; i < go.Children.Count; i++)
                Walk(go.Children[i]);
        }

        foreach (var root in SceneService.Root)
            Walk(root);
        return snap;
    }

    /// <summary>Discover all <c>.biomegraph</c> files in the open project (project-relative paths).</summary>
    public static List<string> DiscoverProjectBiomeGraphs()
    {
        var results = new List<string>();
        string? root = ProjectService.Current?.RootPath;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return results;

        string assetsDir = Path.Combine(root, "Assets");
        if (!Directory.Exists(assetsDir))
            return results;

        try
        {
            foreach (var file in Directory.EnumerateFiles(assetsDir, "*.biomegraph", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                results.Add(rel);
            }
        }
        catch { }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    /// <summary>True 3D outer envelope radius of a planet (including atmosphere &amp; rings), belt, or star.</summary>
    public static float GetBodyEnvelopeRadius(GameObject go)
    {
        if (go == null) return 0f;
        var pt = go.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
        if (pt != null)
        {
            float scale = pt.GetWorldRadiusScale();
            float r = MathF.Max(1f, pt.Radius * scale);
            var atmo = go.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
            float env = r;
            if (atmo != null && atmo.Enabled)
            {
                env = MathF.Max(env, r + MathF.Max(0f, atmo.AtmosphereHeight * scale));
                if (atmo.EnableRings)
                    env = MathF.Max(env, r * MathF.Max(1.1f, atmo.RingOuterRadiusMul));
            }
            return env;
        }
        var af = go.Behaviors.OfType<AsteroidField>().FirstOrDefault();
        if (af != null)
            return MathF.Max(10f, af.FieldRadius);
        if (go.Behaviors.Any(b => b is Light))
            return 260f;
        return 100f;
    }

    /// <summary>Return every planet/moon/belt whose 3D envelope overlaps another body in the scene.</summary>
    public static HashSet<GameObject> FindOverlappingBodies(SolarSystemSnapshot? snap = null, float extraMargin = 40f)
    {
        snap ??= ScanScene();
        var bodies = new List<(GameObject Go, SN.Vector3 Pos, float Env)>();
        foreach (var p in snap.Planets)
            bodies.Add((p, SceneGraphUtil.AccumulateWorld(p).Translation, GetBodyEnvelopeRadius(p)));
        foreach (var b in snap.AsteroidBelts)
            bodies.Add((b, SceneGraphUtil.AccumulateWorld(b).Translation, GetBodyEnvelopeRadius(b)));

        var overlaps = new HashSet<GameObject>();
        for (int i = 0; i < bodies.Count; i++)
        {
            for (int j = i + 1; j < bodies.Count; j++)
            {
                float minDist = bodies[i].Env + bodies[j].Env + extraMargin;
                float dist = SN.Vector3.Distance(bodies[i].Pos, bodies[j].Pos);
                if (dist < minDist)
                {
                    overlaps.Add(bodies[i].Go);
                    overlaps.Add(bodies[j].Go);
                }
            }
        }
        return overlaps;
    }

    /// <summary>Push overlapping planets, moons, and asteroid belts apart in 3D space until every envelope clears.</summary>
    public static int ResolveAllOverlaps(float minGap = 500f)
    {
        var snap = ScanScene();
        var bodies = new List<GameObject>();
        bodies.AddRange(snap.Planets);
        bodies.AddRange(snap.AsteroidBelts);
        if (bodies.Count < 2) return 0;

        int moved = 0;
        for (int iter = 0; iter < 16; iter++)
        {
            bool anyMoved = false;
            for (int i = 0; i < bodies.Count; i++)
            {
                for (int j = i + 1; j < bodies.Count; j++)
                {
                    var a = bodies[i];
                    var b = bodies[j];
                    var pa = SceneGraphUtil.AccumulateWorld(a).Translation;
                    var pb = SceneGraphUtil.AccumulateWorld(b).Translation;
                    float envA = GetBodyEnvelopeRadius(a);
                    float envB = GetBodyEnvelopeRadius(b);
                    float want = envA + envB + minGap;
                    var delta = pb - pa;
                    float dist = delta.Length();
                    if (dist >= want) continue;

                    SN.Vector3 pushDir;
                    if (dist < 1e-3f)
                    {
                        float ang = (i * 1.618f + j * 2.399f) % MathF.Tau;
                        pushDir = new SN.Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
                    }
                    else
                    {
                        pushDir = delta / dist;
                    }

                    // Keep the first (usually home/spawn) body anchored and push the outer body outward
                    var target = b;
                    var nextPos = pa + pushDir * (want + 80f);
                    SceneGraphUtil.SetPositionWorld(target, nextPos);
                    moved++;
                    anyMoved = true;
                }
            }
            if (!anyMoved) break;
        }

        if (moved > 0)
        {
            SceneService.NotifyChanged();
            SceneService.RequestFrame();
        }
        return moved;
    }

    /// <summary>
    /// Suggest a non-overlapping orbital world position along the XZ ecliptic plane
    /// for a new planet of <paramref name="newRadius"/>.
    /// </summary>
    public static SN.Vector3 SuggestNextOrbitPosition(float newRadius, SolarSystemSnapshot? snap = null)
    {
        snap ??= ScanScene();
        if (snap.Planets.Count == 0)
            return SN.Vector3.Zero;

        float maxExtent = 0f;
        for (int i = 0; i < snap.Planets.Count; i++)
        {
            var p = snap.Planets[i];
            float env = GetBodyEnvelopeRadius(p);
            var pos = SceneGraphUtil.AccumulateWorld(p).Translation;
            float dist = new SN.Vector2(pos.X, pos.Z).Length() + env;
            if (dist > maxExtent) maxExtent = dist;
        }
        for (int i = 0; i < snap.AsteroidBelts.Count; i++)
        {
            var b = snap.AsteroidBelts[i];
            float env = GetBodyEnvelopeRadius(b);
            var pos = SceneGraphUtil.AccumulateWorld(b).Translation;
            float dist = new SN.Vector2(pos.X, pos.Z).Length() + env;
            if (dist > maxExtent) maxExtent = dist;
        }

        float gap = MathF.Max(1800f, newRadius * 2.4f);
        float orbitDist = maxExtent + gap + newRadius * 1.4f;
        float angleRad = (snap.Planets.Count * 1.18f) % MathF.Tau;
        return new SN.Vector3(MathF.Cos(angleRad) * orbitDist, 0f, MathF.Sin(angleRad) * orbitDist);
    }

    /// <summary>Suggest a safe moon position outside the host planet's atmosphere and ring envelope.</summary>
    public static SN.Vector3 SuggestMoonPosition(GameObject hostPlanet, float moonRadius)
    {
        float hostEnv = GetBodyEnvelopeRadius(hostPlanet);
        var pt = hostPlanet.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
        float hostR = pt?.Radius ?? 1000f;
        float dist = MathF.Max(hostEnv + moonRadius * 2.6f + 650f, hostR * 2.5f + moonRadius * 2.2f);
        int moonIdx = hostPlanet.Children.Count(c => c.Behaviors.Any(b => b is PlanetTerrain));
        float angle = 0.65f + moonIdx * 2.1f;
        var hostCenter = SceneGraphUtil.AccumulateWorld(hostPlanet).Translation;
        return hostCenter + new SN.Vector3(MathF.Cos(angle) * dist, hostR * 0.22f, MathF.Sin(angle) * dist);
    }

    /// <summary>Create a fully configured planet GameObject and add it to the active scene.</summary>
    public static GameObject CreatePlanet(PlanetCreateOptions opts)
    {
        var go = new GameObject(string.IsNullOrWhiteSpace(opts.Name) ? "Planet" : opts.Name.Trim());
        go.Transform.Position = new Vector3(opts.WorldPosition.X, opts.WorldPosition.Y, opts.WorldPosition.Z);

        var pt = new PlanetTerrain
        {
            Radius = MathF.Max(50f, opts.Radius),
            Seed = opts.Seed,
            EnableWater = opts.EnableWater,
            EnableCaves = opts.EnableCaves,
            MaxLodDepth = opts.Radius >= 5000f ? 8 : (opts.Radius >= 2000f ? 6 : 5),
            ChunkSize = 32,
            LodDistanceMultiplier = opts.Radius >= 5000f ? 2.2f : 3.5f,
            BiomeGraphPath = opts.BiomeGraphPath ?? ""
        };
        ApplyTerrainArchetypeDefaults(pt, opts.Archetype);

        // Bake surface cubemaps asynchronously so creating planets or whole solar systems
        // never freezes the UI thread (planets render live immediately while baking in background).
        bool prevAsync = PlanetTerrain.PreferAsyncSurfaceBake;
        PlanetTerrain.PreferAsyncSurfaceBake = true;
        try
        {
            go.AddBehavior(pt);
        }
        finally
        {
            PlanetTerrain.PreferAsyncSurfaceBake = prevAsync;
        }

        if (opts.AddCollider)
            go.AddBehavior(new PlanetCollider());

        if (opts.AddAtmosphere)
        {
            var atmo = new PlanetAtmosphere();
            ApplyAtmosphereArchetypeDefaults(atmo, opts.Archetype, opts.Radius, opts.EnableRings, opts.EnableAurora);
            go.AddBehavior(atmo);
        }

        if (opts.AddVegetation)
            go.AddBehavior(new PlanetVegetationSystem());

        if (opts.AddWeather)
        {
            var weather = new PlanetWeatherController
            {
                EnableWeather = true,
                DriveAtmosphere = true,
                DrivePostProcessFog = true,
                DriveWind = true,
                ForceSnowWeather = opts.Archetype == PlanetArchetype.FrozenTundra
            };
            go.AddBehavior(weather);
        }

        if (opts.AddLifeStreaming)
            go.AddBehavior(new PlanetLifeStreaming());

        if (opts.AddPlayerSpawner)
        {
            go.AddBehavior(new PlanetPlayerSpawner
            {
                SpawnOnStart = true,
                FirstPerson = true,
                AttachPlanetTool = true,
                AttachPostProcess = true
            });
        }

        if (opts.Parent != null)
        {
            // Convert world position into parent-local space
            var parentW = SceneGraphUtil.AccumulateWorld(opts.Parent);
            if (SN.Matrix4x4.Invert(parentW, out var invParent))
            {
                var local = SN.Vector3.Transform(opts.WorldPosition, invParent);
                go.Transform.Position = new Vector3(local.X, local.Y, local.Z);
            }
            opts.Parent.AddChild(go);
        }
        else
        {
            SceneService.Add(go);
        }

        SceneService.NotifyChanged();
        return go;
    }

    /// <summary>Create a star / sun Light object (directional or point) in the scene.</summary>
    public static GameObject CreateStar(
        string name = "Sun",
        SN.Vector3 position = default,
        LightType lightType = LightType.Directional,
        float intensity = 1.15f,
        float kelvin = 5800f,
        bool castShadows = true)
    {
        var go = new GameObject(string.IsNullOrWhiteSpace(name) ? "Sun" : name.Trim());
        go.Transform.Position = new Vector3(position.X, position.Y, position.Z);
        if (lightType == LightType.Directional)
            go.Transform.Rotation = new Vector3(38f, -32f, 0f);

        var light = new Light
        {
            Type = lightType,
            Intensity = MathF.Max(0.05f, intensity),
            CastShadows = castShadows,
            UseColorTemperature = true,
            ColorTemperature = Math.Clamp(kelvin, 1000f, 20000f),
            Color = KelvinToPreviewColor(kelvin),
            Range = lightType == LightType.Point ? 50000f : 10f
        };
        go.AddBehavior(light);
        SceneService.Add(go);
        SceneService.NotifyChanged();
        return go;
    }

    /// <summary>Create an <see cref="AsteroidField"/> at the given world position.</summary>
    public static GameObject CreateAsteroidBelt(
        string name = "Asteroid Belt",
        SN.Vector3 position = default,
        int count = 64,
        float fieldRadius = 450f,
        float minRadius = 1.2f,
        float maxRadius = 18f,
        int seed = 101)
    {
        var go = new GameObject(string.IsNullOrWhiteSpace(name) ? "Asteroid Belt" : name.Trim());
        go.Transform.Position = new Vector3(position.X, position.Y, position.Z);
        var field = new AsteroidField
        {
            Count = Math.Clamp(count, 1, 2000),
            FieldRadius = MathF.Max(10f, fieldRadius),
            MinRadius = MathF.Max(0.1f, minRadius),
            MaxRadius = MathF.Max(minRadius + 0.5f, maxRadius),
            Seed = seed
        };
        go.AddBehavior(field);
        SceneService.Add(go);
        SceneService.NotifyChanged();
        return go;
    }

    /// <summary>Ensure a deep-space <see cref="Skybox"/> exists in the scene and return its GameObject.</summary>
    public static GameObject EnsureSpaceSkybox(Color? topColor = null, Color? bottomColor = null, float ambient = 0.25f)
    {
        var snap = ScanScene();
        GameObject go;
        Skybox sky;
        if (snap.SkyboxObject != null)
        {
            go = snap.SkyboxObject;
            sky = go.Behaviors.OfType<Skybox>().First();
        }
        else
        {
            go = new GameObject("Space Skybox");
            sky = new Skybox();
            go.AddBehavior(sky);
            SceneService.Add(go);
        }

        sky.Mode = SkyMode.Gradient;
        sky.Top = topColor ?? Color.Parse("#050814");
        sky.Bottom = bottomColor ?? Color.Parse("#02030A");
        sky.Ambient = Math.Clamp(ambient, 0.05f, 1.5f);
        SceneService.NotifyChanged();
        return go;
    }

    /// <summary>Ensure a main <see cref="Camera"/> exists and set its Far clip to cover the full solar system.</summary>
    public static GameObject EnsureMainCamera(float? customFar = null)
    {
        var snap = ScanScene();
        GameObject go;
        Camera cam;
        if (snap.Cameras.Count > 0)
        {
            go = snap.Cameras.FirstOrDefault(c => c.Behaviors.OfType<Camera>().Any(x => x.IsMain))
                ?? snap.Cameras[0];
            cam = go.Behaviors.OfType<Camera>().First();
        }
        else
        {
            go = new GameObject("Main Camera");
            cam = new Camera { IsMain = true, FieldOfView = 65f, Near = 0.1f, Far = 80000f };
            go.AddBehavior(cam);
            go.AddBehavior(new AudioListener());
            go.Transform.Position = new Vector3(0, 1400, 2600);
            SceneService.Add(go);
        }

        cam.IsMain = true;
        cam.Far = customFar ?? ComputeRecommendedFarClip(snap);
        SceneService.NotifyChanged();
        return go;
    }

    /// <summary>Compute a generous camera far-clip distance covering every planet and asteroid belt in the scene.</summary>
    public static float ComputeRecommendedFarClip(SolarSystemSnapshot? snap = null)
    {
        snap ??= ScanScene();
        float maxDist = 8000f;
        for (int i = 0; i < snap.Planets.Count; i++)
        {
            var p = snap.Planets[i];
            var pt = p.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
            float r = pt?.Radius ?? 1000f;
            float d = SceneGraphUtil.AccumulateWorld(p).Translation.Length() + r * 4f;
            if (d > maxDist) maxDist = d;
        }
        for (int i = 0; i < snap.AsteroidBelts.Count; i++)
        {
            var b = snap.AsteroidBelts[i];
            var af = b.Behaviors.OfType<AsteroidField>().FirstOrDefault();
            float d = SceneGraphUtil.AccumulateWorld(b).Translation.Length() + (af?.FieldRadius ?? 200f) * 3f;
            if (d > maxDist) maxDist = d;
        }
        return MathF.Ceiling(maxDist / 1000f) * 1000f;
    }

    /// <summary>
    /// Create a brand-new <c>.biomegraph</c> file on disk under <c>Assets/BiomeGraph/</c>
    /// tailored to <paramref name="archetype"/>, assign it to <paramref name="planet"/> (if provided),
    /// and return both the project-relative path and absolute path.
    /// </summary>
    public static (string RelPath, string AbsPath) CreateNewBiomeGraphFile(
        string graphName,
        PlanetArchetype archetype = PlanetArchetype.TemperateOcean,
        PlanetTerrain? assignToPlanet = null,
        bool useVoxelWater = false,
        int voxelWaterResolution = 16,
        bool voxelWaterFloodCaves = true)
    {
        string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(graphName) ? "NewPlanetBiomes" : graphName.Trim());
        if (!safeName.EndsWith(".biomegraph", StringComparison.OrdinalIgnoreCase))
            safeName += ".biomegraph";

        string root = ProjectService.Current?.RootPath ?? Directory.GetCurrentDirectory();
        string dir = Path.Combine(root, "Assets", "BiomeGraph");
        Directory.CreateDirectory(dir);

        string absPath = Path.Combine(dir, safeName);
        int suffix = 1;
        string stem = Path.GetFileNameWithoutExtension(safeName);
        while (File.Exists(absPath))
        {
            absPath = Path.Combine(dir, $"{stem}_{suffix++}.biomegraph");
        }

        var graph = BuildBiomeGraphForArchetype(archetype);
        if (graph.OutputNode is { } output)
        {
            output.UseVoxelWater = useVoxelWater;
            output.VoxelWaterResolution = Math.Clamp(voxelWaterResolution, 8, 32);
            output.VoxelWaterFloodCaves = voxelWaterFloodCaves;
        }
        graph.SaveToFile(absPath);

        string relPath = Path.GetRelativePath(root, absPath).Replace('\\', '/');
        if (assignToPlanet != null)
            AssignBiomeGraph(assignToPlanet, relPath);

        return (relPath, absPath);
    }

    /// <summary>Assign an existing <c>.biomegraph</c> path onto a planet and apply it immediately.</summary>
    public static void AssignBiomeGraph(PlanetTerrain planet, string path)
    {
        if (planet == null || string.IsNullOrWhiteSpace(path)) return;
        string stored = path.Trim();
        string? root = ProjectService.Current?.RootPath;
        if (!string.IsNullOrWhiteSpace(root) && Path.IsPathRooted(stored))
        {
            try
            {
                string rel = Path.GetRelativePath(root, stored);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                    stored = rel.Replace('\\', '/');
            }
            catch { }
        }
        else
        {
            stored = stored.Replace('\\', '/');
        }

        planet.BiomeGraphPath = stored;
        bool prevAsync = PlanetTerrain.PreferAsyncSurfaceBake;
        PlanetTerrain.PreferAsyncSurfaceBake = true;
        try
        {
            planet.TryLoadBiomeGraph();
        }
        finally
        {
            PlanetTerrain.PreferAsyncSurfaceBake = prevAsync;
        }
        SceneService.NotifyChanged();
    }

    /// <summary>
    /// Spawn a scene object (primitive, prefab, model, or empty) directly onto a planet's crust
    /// at the specified latitude &amp; longitude, aligned to local planet-up.
    /// </summary>
    public static GameObject? PlaceObjectOnPlanetSurface(
        GameObject planetGo,
        string objectName,
        float latitudeDeg,
        float longitudeDeg,
        float heightOffset = 0.5f,
        string? assetPath = null,
        string primitiveKind = "Cube")
    {
        if (planetGo == null) return null;
        var pt = planetGo.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();

        GameObject? spawned = null;
        if (!string.IsNullOrWhiteSpace(assetPath))
        {
            string resolved = ResolveProjectPath(assetPath);
            if (File.Exists(resolved))
            {
                if (Path.GetExtension(resolved).Equals(".prefab", StringComparison.OrdinalIgnoreCase))
                    spawned = Prefab.Load(resolved)?.Instantiate();
                else
                    spawned = ModelImporter.ImportModel(resolved);
            }
        }

        if (spawned == null)
        {
            spawned = new GameObject(string.IsNullOrWhiteSpace(objectName) ? primitiveKind : objectName.Trim());
            Mesh? mesh = primitiveKind switch
            {
                "Sphere" => Mesh.CreateUvSphere(20, 14, 1f),
                "Cylinder" => Mesh.CreateCylinder(16, 0.6f, 2f),
                "Cone" => Mesh.CreateCone(16, 0.8f, 2f),
                "Empty" => null,
                _ => Mesh.CreateCube()
            };
            if (mesh != null)
            {
                spawned.AddBehavior(new MeshFilter { Mesh = mesh });
                spawned.AddBehavior(new MeshRenderer());
                spawned.AddBehavior(new BoxCollider());
            }
        }
        else if (!string.IsNullOrWhiteSpace(objectName))
        {
            spawned.Name = objectName.Trim();
        }

        float lat = latitudeDeg * (MathF.PI / 180f);
        float lon = longitudeDeg * (MathF.PI / 180f);
        var dir = SN.Vector3.Normalize(new SN.Vector3(
            MathF.Cos(lat) * MathF.Cos(lon),
            MathF.Sin(lat),
            MathF.Cos(lat) * MathF.Sin(lon)));

        float localR = pt != null ? pt.SampleLocalCrustRadius(dir) : 1000f;
        if (localR < 1f) localR = pt?.Radius ?? 1000f;
        var localPos = dir * (localR + heightOffset);

        spawned.Transform.Position = new Vector3(localPos.X, localPos.Y, localPos.Z);
        var refAxis = MathF.Abs(dir.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var fwd = SN.Vector3.Normalize(SN.Vector3.Cross(refAxis, dir));
        TransformUtil.AlignLocalUp(spawned.Transform, dir, fwd);

        planetGo.AddChild(spawned);
        SceneService.NotifyChanged();
        return spawned;
    }

    /// <summary>Attach or update an <see cref="OrbitalBody"/> component on a celestial body.</summary>
    public static OrbitalBody AttachOrbitalBody(
        GameObject body,
        float semiMajorAxis,
        float orbitalPeriodSeconds,
        float eccentricity = 0f,
        float inclinationDeg = 0f,
        float longitudeOfAscendingNodeDeg = 0f,
        float initialPhaseDeg = 0f,
        float axialTiltDeg = 0f,
        float rotationPeriodSeconds = 0f,
        string hostBodyName = "",
        bool simulateInEditMode = false)
    {
        if (body == null) throw new ArgumentNullException(nameof(body));

        var orbit = body.Behaviors.OfType<OrbitalBody>().FirstOrDefault();
        if (orbit == null)
        {
            orbit = new OrbitalBody();
            body.AddBehavior(orbit);
        }

        orbit.HostBodyName = hostBodyName ?? "";
        orbit.SemiMajorAxis = MathF.Max(0f, semiMajorAxis);
        orbit.Eccentricity = Math.Clamp(eccentricity, 0f, 0.95f);
        orbit.InclinationDeg = inclinationDeg;
        orbit.LongitudeOfAscendingNodeDeg = longitudeOfAscendingNodeDeg;
        orbit.OrbitalPeriodSeconds = MathF.Max(0f, orbitalPeriodSeconds);
        orbit.InitialPhaseDeg = initialPhaseDeg;
        orbit.AxialTiltDeg = axialTiltDeg;
        orbit.RotationPeriodSeconds = rotationPeriodSeconds;
        orbit.SimulateInEditMode = simulateInEditMode;
        SceneService.NotifyChanged();
        return orbit;
    }

    static void AttachDefaultPresetOrbits(IEnumerable<GameObject> created)
    {
        foreach (var go in created)
            if (go != null && go.GetComponent<PlanetTerrain>() != null)
                AttachDefaultOrbit(go);
    }

    /// <summary>
    /// Attach a circular orbit that starts exactly where <paramref name="go"/> is now, so entering Play
    /// never teleports the body. A body at the system origin only gets a day/night spin.
    /// </summary>
    public static OrbitalBody AttachDefaultOrbit(GameObject go)
    {
        var p = go.Transform.LocalPosition;
        float dist = p.Length();
        bool moon = go.Parent != null;
        float day = MathF.Max(60f, (go.GetComponent<PlanetAtmosphere>()?.DayLengthMinutes ?? 10f) * 60f);
        if (dist < (moon ? 1f : 100f))
            return AttachOrbitalBody(go, 0f, 0f, axialTiltDeg: 15f, rotationPeriodSeconds: day);

        const float toDeg = 180f / MathF.PI;
        float azimuth = MathF.Atan2(p.Z, p.X) * toDeg;
        float elevation = MathF.Asin(Math.Clamp(p.Y / dist, -1f, 1f)) * toDeg;
        // At phase 90 an orbit inclined by `elevation` passes through p when the node is 90 degrees behind it.
        float speed = moon ? 12f : 15f;
        float period = MathF.Max(moon ? 600f : 1800f, MathF.Tau * dist / speed);
        return AttachOrbitalBody(go, dist, period,
            inclinationDeg: elevation,
            longitudeOfAscendingNodeDeg: azimuth - 90f,
            initialPhaseDeg: 90f,
            axialTiltDeg: moon ? 2f : 15f,
            rotationPeriodSeconds: moon ? period : day);
    }

    /// <summary>Add a ready-to-fly spacecraft that parks beside the player when Play starts.</summary>
    public static GameObject CreateSpacecraft(GameObject? nearPlanet = null, string name = "Spacecraft")
    {
        EnsurePlayableSystem();
        var snap = ScanScene();
        nearPlanet ??= snap.Planets.FirstOrDefault(g => g.GetComponent<PlanetPlayerSpawner>() != null)
                       ?? snap.Planets.FirstOrDefault();

        var ship = new GameObject(string.IsNullOrWhiteSpace(name) ? "Spacecraft" : name.Trim());
        void Part(string part, SN.Vector3 at, SN.Vector3 size)
        {
            var c = new GameObject(part);
            c.Transform.LocalPosition = at;
            c.Transform.LocalScale = size;
            c.AddBehavior(new MeshFilter { Mesh = Mesh.CreateCube() });
            c.AddBehavior(new MeshRenderer());
            ship.AddChild(c);
        }
        // Forward is -Z.
        Part("Hull", SN.Vector3.Zero, new SN.Vector3(2f, 1.2f, 5f));
        Part("Cockpit", new SN.Vector3(0f, 0.85f, -0.6f), new SN.Vector3(1.1f, 0.6f, 1.6f));
        Part("Wings", new SN.Vector3(0f, -0.1f, 0.8f), new SN.Vector3(6f, 0.25f, 1.8f));
        Part("Tail", new SN.Vector3(0f, 1f, 2f), new SN.Vector3(0.2f, 1.2f, 1f));
        ship.AddBehavior(new BoxCollider { Size = new Vector3(2.4, 1.6, 5) });
        var ctrl = new SpacecraftController { ParkNearPlayerOnStart = true, LandingGroundClearance = 1f, HullRadius = 0.8f };
        ship.AddBehavior(ctrl);

        if (nearPlanet?.GetComponent<PlanetTerrain>() is { } pt)
        {
            var center = nearPlanet.Transform.WorldPosition;
            var seed = nearPlanet.GetComponent<PlanetPlayerSpawner>()?.GetPreviewLodCameraPosition() ?? SN.Vector3.Zero;
            var dir = PlanetSurfaceFrame.NormalizeOr(seed == SN.Vector3.Zero ? SN.Vector3.UnitY : seed - center, SN.Vector3.UnitY);
            float r = pt.SampleCollisionRadius(dir);
            if (r < 1f) r = pt.Radius;
            ship.Transform.LocalPosition = center + dir * (r + ctrl.LandingGroundClearance);
            ship.Transform.LocalRotation = TransformUtil.LookRotation(PlanetSurfaceFrame.Transport(-SN.Vector3.UnitZ, dir), dir);
        }

        SceneService.Add(ship);
        SceneService.NotifyChanged();
        return ship;
    }

    /// <summary>Generate a complete multi-body solar system from a starter preset.</summary>
    public static List<GameObject> GeneratePresetSystem(SolarSystemPreset preset, bool clearExistingBodies = false, string? defaultBiomeGraph = null, bool attachOrbits = false)
    {
        if (clearExistingBodies)
        {
            var existing = ScanScene();
            var toRemove = new HashSet<GameObject>();
            foreach (var g in existing.Planets) toRemove.Add(g);
            foreach (var g in existing.AsteroidBelts) toRemove.Add(g);
            foreach (var g in existing.Stars) toRemove.Add(g);
            foreach (var g in toRemove)
            {
                if (g.Parent != null) g.RemoveFromParent();
                else SceneService.Remove(g);
            }
        }

        var created = new List<GameObject>();
        string graph = defaultBiomeGraph ?? "";

        switch (preset)
        {
            case SolarSystemPreset.EarthAndMoon:
            {
                created.Add(EnsureSpaceSkybox(Color.Parse("#040712"), Color.Parse("#020309"), 0.24f));
                created.Add(CreateStar("Sol", new SN.Vector3(-8500f, 3800f, -6500f), LightType.Directional, 1.15f, 5800f));
                var earth = CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Terra",
                    Archetype = PlanetArchetype.TemperateOcean,
                    Radius = 1000f,
                    Seed = 42,
                    WorldPosition = SN.Vector3.Zero,
                    BiomeGraphPath = graph,
                    AddPlayerSpawner = true,
                    EnableWater = true,
                    EnableAurora = true
                });
                created.Add(earth);
                created.Add(CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Luna",
                    Archetype = PlanetArchetype.RockyMoon,
                    Radius = 260f,
                    Seed = 108,
                    WorldPosition = SuggestMoonPosition(earth, 260f),
                    AddAtmosphere = false,
                    AddWeather = false,
                    AddVegetation = false,
                    EnableWater = false,
                    Parent = earth
                }));
                created.Add(CreateAsteroidBelt("Outer Belt", new SN.Vector3(4600f, 180f, -2200f), count: 72, fieldRadius: 750f, minRadius: 1.5f, maxRadius: 22f, seed: 303));
                break;
            }

            case SolarSystemPreset.BinaryHorizon:
            {
                created.Add(EnsureSpaceSkybox(Color.Parse("#080514"), Color.Parse("#030208"), 0.26f));
                created.Add(CreateStar("Helios A", new SN.Vector3(-12000f, 4500f, -9000f), LightType.Directional, 1.2f, 5400f));
                created.Add(CreateStar("Helios B", new SN.Vector3(-9500f, 2200f, -11000f), LightType.Point, 0.85f, 9200f, castShadows: false));
                var home = CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Oceana",
                    Archetype = PlanetArchetype.TemperateOcean,
                    Radius = 1100f,
                    Seed = 77,
                    WorldPosition = SN.Vector3.Zero,
                    BiomeGraphPath = graph,
                    AddPlayerSpawner = true,
                    EnableWater = true
                });
                created.Add(home);
                var ringed = CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Aurelia",
                    Archetype = PlanetArchetype.RingedGiant,
                    Radius = 1600f,
                    Seed = 214,
                    WorldPosition = new SN.Vector3(6800f, 320f, 4100f),
                    EnableRings = true,
                    EnableWater = false,
                    AddWeather = false,
                    AddVegetation = false
                });
                created.Add(ringed);
                created.Add(CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Aurelia Minor",
                    Archetype = PlanetArchetype.FrozenTundra,
                    Radius = 320f,
                    Seed = 409,
                    WorldPosition = SuggestMoonPosition(ringed, 320f),
                    EnableWater = false,
                    AddVegetation = false,
                    Parent = ringed
                }));
                created.Add(CreateAsteroidBelt("Trojan Field", new SN.Vector3(-4200f, -180f, 5400f), count: 96, fieldRadius: 900f, minRadius: 2f, maxRadius: 26f, seed: 515));
                break;
            }

            case SolarSystemPreset.AlienNebula:
            {
                created.Add(EnsureSpaceSkybox(Color.Parse("#120624"), Color.Parse("#050310"), 0.28f));
                created.Add(CreateStar("Vega Prime", new SN.Vector3(-9000f, 5000f, -7000f), LightType.Directional, 1.1f, 9500f));
                var main = CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Xylar",
                    Archetype = PlanetArchetype.AlienViolet,
                    Radius = 1200f,
                    Seed = 909,
                    WorldPosition = SN.Vector3.Zero,
                    BiomeGraphPath = graph,
                    AddPlayerSpawner = true,
                    EnableAurora = true,
                    EnableRings = true,
                    EnableWater = true
                });
                created.Add(main);
                created.Add(CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Cryo IV",
                    Archetype = PlanetArchetype.FrozenTundra,
                    Radius = 520f,
                    Seed = 1201,
                    WorldPosition = new SN.Vector3(-4200f, 460f, 3600f),
                    EnableAurora = true,
                    EnableWater = false,
                    AddVegetation = false
                }));
                created.Add(CreateAsteroidBelt("Crystal Drift", new SN.Vector3(3800f, 120f, -3100f), count: 84, fieldRadius: 680f, minRadius: 1.2f, maxRadius: 18f, seed: 707));
                break;
            }

            case SolarSystemPreset.InnerSystemFourWorlds:
            {
                created.Add(EnsureSpaceSkybox(Color.Parse("#040610"), Color.Parse("#020307"), 0.22f));
                created.Add(CreateStar("Primary Star", new SN.Vector3(-16000f, 5200f, -12000f), LightType.Directional, 1.25f, 6000f));
                created.Add(CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Pyros",
                    Archetype = PlanetArchetype.VolcanicWorld,
                    Radius = 720f,
                    Seed = 13,
                    WorldPosition = new SN.Vector3(-4600f, -120f, -2400f),
                    EnableWater = true,
                    AddVegetation = false
                }));
                var terra = CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Gaia",
                    Archetype = PlanetArchetype.TemperateOcean,
                    Radius = 1000f,
                    Seed = 42,
                    WorldPosition = SN.Vector3.Zero,
                    BiomeGraphPath = graph,
                    AddPlayerSpawner = true,
                    EnableWater = true
                });
                created.Add(terra);
                created.Add(CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Selene",
                    Archetype = PlanetArchetype.RockyMoon,
                    Radius = 240f,
                    Seed = 88,
                    WorldPosition = SuggestMoonPosition(terra, 240f),
                    AddAtmosphere = false,
                    AddWeather = false,
                    AddVegetation = false,
                    EnableWater = false,
                    Parent = terra
                }));
                created.Add(CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Ares",
                    Archetype = PlanetArchetype.DesertWorld,
                    Radius = 860f,
                    Seed = 319,
                    WorldPosition = new SN.Vector3(5200f, 160f, -1800f),
                    EnableWater = false,
                    AddVegetation = false
                }));
                created.Add(CreatePlanet(new PlanetCreateOptions
                {
                    Name = "Kronos",
                    Archetype = PlanetArchetype.RingedGiant,
                    Radius = 1650f,
                    Seed = 640,
                    WorldPosition = new SN.Vector3(12800f, 680f, 6600f),
                    EnableRings = true,
                    EnableWater = false,
                    AddWeather = false,
                    AddVegetation = false
                }));
                created.Add(CreateAsteroidBelt("Main Belt", new SN.Vector3(6400f, -240f, 5200f), count: 96, fieldRadius: 1100f, minRadius: 2f, maxRadius: 24f, seed: 808));
                break;
            }
        }

        if (attachOrbits)
            AttachDefaultPresetOrbits(created);

        EnsureMainCamera();
        SceneService.NotifyChanged();
        return created;
    }

    /// <summary>Ensure the current scene has a sun light, space skybox, main camera, and a player spawner.</summary>
    public static int EnsurePlayableSystem()
    {
        int added = 0;
        var snap = ScanScene();
        if (snap.SkyboxObject == null)
        {
            EnsureSpaceSkybox();
            added++;
        }
        if (snap.Stars.Count == 0)
        {
            CreateStar("Sun", new SN.Vector3(-6000f, 3500f, -4500f));
            added++;
        }
        if (snap.Cameras.Count == 0)
        {
            EnsureMainCamera();
            added++;
        }
        if (snap.Spawners.Count == 0 && snap.Planets.Count > 0)
        {
            snap.Planets[0].AddBehavior(new PlanetPlayerSpawner
            {
                SpawnOnStart = true,
                FirstPerson = true,
                AttachPlanetTool = true,
                AttachPostProcess = true
            });
            added++;
        }
        if (added > 0)
            SceneService.NotifyChanged();
        return added;
    }

    /// <summary>Approximate preview color for a planet on the 2D solar system map.</summary>
    public static Color ResolvePlanetPreviewColor(GameObject planetGo)
    {
        var atmo = planetGo.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
        if (atmo != null && atmo.Enabled)
        {
            byte r = (byte)Math.Clamp((int)(atmo.ZenithTintR * 255f), 45, 245);
            byte g = (byte)Math.Clamp((int)(atmo.ZenithTintG * 255f), 45, 245);
            byte b = (byte)Math.Clamp((int)(atmo.ZenithTintB * 255f), 45, 245);
            return Color.FromRgb(r, g, b);
        }
        var pt = planetGo.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
        var biomes = pt?.Config?.Biomes;
        if (biomes is { Length: > 0 })
        {
            var pick = biomes.FirstOrDefault(x => x != null && !x.SpawnWater) ?? biomes[0];
            if (pick != null)
            {
                byte r = (byte)Math.Clamp((int)(pick.BaseColorR * 255f), 60, 235);
                byte g = (byte)Math.Clamp((int)(pick.BaseColorG * 255f), 60, 235);
                byte b = (byte)Math.Clamp((int)(pick.BaseColorB * 255f), 60, 235);
                return Color.FromRgb(r, g, b);
            }
        }
        return Color.Parse("#8B95A8");
    }

    /// <summary>Approximate preview RGB color from black-body Kelvin temperature (1000..20000 K).</summary>
    public static Color KelvinToPreviewColor(float kelvin)
    {
        float t = Math.Clamp(kelvin, 1000f, 20000f) / 100f;
        float r, g, b;
        if (t <= 66f)
        {
            r = 255f;
            g = Math.Clamp(99.4708025861f * MathF.Log(MathF.Max(1f, t)) - 161.1195681661f, 0f, 255f);
            b = t <= 19f ? 0f : Math.Clamp(138.5177312231f * MathF.Log(MathF.Max(1f, t - 10f)) - 305.0447927307f, 0f, 255f);
        }
        else
        {
            r = Math.Clamp(329.698727446f * MathF.Pow(t - 60f, -0.1332047592f), 0f, 255f);
            g = Math.Clamp(288.1221695283f * MathF.Pow(t - 60f, -0.0755148492f), 0f, 255f);
            b = 255f;
        }
        return Color.FromRgb((byte)r, (byte)g, (byte)b);
    }

    static void ApplyTerrainArchetypeDefaults(PlanetTerrain pt, PlanetArchetype archetype)
    {
        switch (archetype)
        {
            case PlanetArchetype.TemperateOcean:
                pt.SeaLevelFraction = 0.52f;
                pt.TemperatureBias = 0f;
                pt.MoistureBias = 0.05f;
                break;
            case PlanetArchetype.DesertWorld:
                pt.SeaLevelFraction = 0.15f;
                pt.EnableWater = false;
                pt.TemperatureBias = 0.35f;
                pt.MoistureBias = -0.35f;
                pt.RidgeStrength = 0.25f;
                break;
            case PlanetArchetype.FrozenTundra:
                pt.SeaLevelFraction = 0.42f;
                pt.TemperatureBias = -0.45f;
                pt.MoistureBias = 0.15f;
                break;
            case PlanetArchetype.VolcanicWorld:
                pt.SeaLevelFraction = 0.30f;
                pt.TemperatureBias = 0.5f;
                pt.MoistureBias = -0.45f;
                pt.RidgeStrength = 0.45f;
                break;
            case PlanetArchetype.AlienViolet:
                pt.SeaLevelFraction = 0.50f;
                pt.TemperatureBias = 0.1f;
                pt.MoistureBias = 0.2f;
                pt.WaterScatterStrength = 0.85f;
                break;
            case PlanetArchetype.RingedGiant:
                pt.SeaLevelFraction = 0.25f;
                pt.EnableWater = false;
                pt.RidgeStrength = 0.18f;
                break;
            case PlanetArchetype.RockyMoon:
                pt.SeaLevelFraction = 0.0f;
                pt.EnableWater = false;
                pt.TemperatureBias = -0.3f;
                pt.MoistureBias = -0.5f;
                pt.BasinStrength = 0.35f;
                break;
        }
    }

    static void ApplyAtmosphereArchetypeDefaults(
        PlanetAtmosphere atmo, PlanetArchetype archetype, float radius, bool rings, bool aurora)
    {
        float heightScale = Math.Clamp(radius / 1000f, 0.4f, 4f);
        switch (archetype)
        {
            case PlanetArchetype.TemperateOcean:
                atmo.Preset = PlanetAtmospherePreset.EarthLike;
                atmo.EnableClouds = true;
                break;
            case PlanetArchetype.DesertWorld:
                atmo.Preset = PlanetAtmospherePreset.Thin;
                atmo.ZenithTintR = 0.72f; atmo.ZenithTintG = 0.46f; atmo.ZenithTintB = 0.28f;
                atmo.HorizonTintR = 0.96f; atmo.HorizonTintG = 0.74f; atmo.HorizonTintB = 0.52f;
                atmo.CloudCoverage = 0.18f;
                break;
            case PlanetArchetype.FrozenTundra:
                atmo.Preset = PlanetAtmospherePreset.Thin;
                atmo.ZenithTintR = 0.32f; atmo.ZenithTintG = 0.56f; atmo.ZenithTintB = 0.95f;
                atmo.HorizonTintR = 0.78f; atmo.HorizonTintG = 0.90f; atmo.HorizonTintB = 1.0f;
                atmo.CloudCoverage = 0.52f;
                break;
            case PlanetArchetype.VolcanicWorld:
                atmo.Preset = PlanetAtmospherePreset.Dense;
                atmo.ZenithTintR = 0.52f; atmo.ZenithTintG = 0.18f; atmo.ZenithTintB = 0.12f;
                atmo.HorizonTintR = 0.95f; atmo.HorizonTintG = 0.42f; atmo.HorizonTintB = 0.18f;
                atmo.CloudCoverage = 0.62f;
                atmo.CloudColorR = 0.45f; atmo.CloudColorG = 0.36f; atmo.CloudColorB = 0.34f;
                break;
            case PlanetArchetype.AlienViolet:
                atmo.Preset = PlanetAtmospherePreset.AlienViolet;
                atmo.EnableClouds = true;
                break;
            case PlanetArchetype.RingedGiant:
                atmo.Preset = PlanetAtmospherePreset.Dense;
                atmo.ZenithTintR = 0.76f; atmo.ZenithTintG = 0.64f; atmo.ZenithTintB = 0.46f;
                atmo.HorizonTintR = 0.94f; atmo.HorizonTintG = 0.84f; atmo.HorizonTintB = 0.66f;
                atmo.CloudCoverage = 0.72f;
                break;
            default:
                atmo.Preset = PlanetAtmospherePreset.Thin;
                atmo.EnableClouds = false;
                break;
        }

        atmo.AtmosphereHeight = MathF.Round(220f * heightScale);
        atmo.CloudBaseHeight = MathF.Round(120f * heightScale);
        atmo.CloudTopHeight = MathF.Round(220f * heightScale);
        atmo.EnableRings = rings || archetype == PlanetArchetype.RingedGiant;
        atmo.EnableAurora = aurora;
    }

    static BiomeGraph BuildBiomeGraphForArchetype(PlanetArchetype archetype)
    {
        var g = BiomeGraph.CreateDefault();
        if (archetype == PlanetArchetype.VolcanicWorld)
        {
            var volcano = g.AddNode<BiomeVolcanoNode>();
            volcano.EditorX = 520; volcano.EditorY = 540;
            volcano.Density = 0.45f; volcano.Height = 95f;
            var lavaRiver = g.AddNode<BiomeLavaRiverNode>();
            lavaRiver.EditorX = 520; lavaRiver.EditorY = 700;
        }
        else if (archetype == PlanetArchetype.RingedGiant)
        {
            var rings = g.AddNode<BiomePlanetaryRingsNode>();
            rings.EditorX = 520; rings.EditorY = 560;
        }
        else if (archetype == PlanetArchetype.AlienViolet || archetype == PlanetArchetype.FrozenTundra)
        {
            var aurora = g.AddNode<BiomeAuroraNode>();
            aurora.EditorX = 520; aurora.EditorY = 560;
        }
        return g;
    }

    static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        return new string(chars).Trim();
    }

    static string ResolveProjectPath(string path)
    {
        string norm = path.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(norm)) return norm;
        string? root = ProjectService.Current?.RootPath;
        if (!string.IsNullOrEmpty(root))
        {
            string candidate = Path.Combine(root, norm);
            if (File.Exists(candidate)) return candidate;
        }
        return norm;
    }
}
