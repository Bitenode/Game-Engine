#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Biome.Graph;

/// <summary>In-memory checks for biome-graph leftovers (no play mode required).</summary>
public static class BiomeGraphSmokeChecks
{
    public static string RunAll()
    {
        var sb = new StringBuilder();
        int fail = 0;

        void Check(string name, bool ok, string detail = "")
        {
            if (ok) sb.AppendLine($"PASS  {name}");
            else
            {
                fail++;
                sb.AppendLine($"FAIL  {name}{(detail.Length > 0 ? ": " + detail : "")}");
            }
        }

        var g = BiomeGraph.CreateDefault();
        var grass = g.Nodes.OfType<BiomeLayerNode>().First(n => n.BiomeName == "Grassland");
        grass.WeatherProfileId = "Temperate";
        grass.VegetationProfileId = "Grassland";

        var season = g.AddNode<BiomeSeasonNode>();
        season.SeasonPhase = 0.25f;
        season.SnowLineAltitude = 0.66f;
        season.GrowthMultiplier = 1.4f;

        var weather = g.AddNode<BiomeWeatherProfileNode>();
        weather.ProfileId = "Temperate";
        weather.RainChance = 0.55f;
        weather.SnowChance = 0.02f;
        weather.StormChance = 0.08f;
        weather.WindBias = 1.3f;
        weather.CloudCoverageBias = 1.2f;
        weather.FogDensityBias = 0.9f;

        var flora = g.AddNode<BiomeFloraLayerNode>();
        flora.TargetBiome = "Grassland";
        flora.ProfileId = "Grassland";
        flora.GrassDensity = 0.7f;
        flora.BushDensity = 0.45f;
        flora.TreeDensity = 0.5f;

        var fauna = g.AddNode<BiomeFaunaLayerNode>();
        fauna.SpeciesId = "Deer";
        fauna.TargetBiome = "Grassland";
        fauna.BiomeMask = "Grassland,Forest";
        fauna.Density = 0.2f;

        var cloud = g.AddNode<BiomeCloudLayerNode>();
        cloud.CloudType = "Stratus";
        cloud.Coverage = 0.7f;
        cloud.Density = 1.1f;

        var wetland = g.AddNode<BiomeWetlandNode>();
        wetland.TargetBiome = "Grassland";
        wetland.FloodDepth = 2.5f;
        wetland.ReedDensity = 0.6f;
        wetland.MoistureBoost = 0.4f;

        var scatter = g.AddNode<BiomeScatterLayerNode>();
        scatter.TargetBiome = "Grassland";
        scatter.RockDensity = 0.5f;
        scatter.ProfileId = "Default";

        var underwater = g.AddNode<BiomeUnderwaterLifeNode>();
        underwater.ProfileId = "Ocean";
        underwater.KelpDensity = 0.3f;

        var vein = g.AddNode<BiomeResourceVeinNode>();
        vein.ResourceId = "Iron";
        vein.Density = 0.4f;
        vein.CaveOnlyBias = 0.8f;

        var output = g.OutputNode!;
        g.Connect(flora.Outputs[0], output.FindInput("Life")!);
        g.Connect(scatter.Outputs[0], output.FindInput("Scatter")!);
        g.Connect(cloud.Outputs[0], output.FindInput("Atmosphere")!);

        var result = g.Compile();

        Check("season phase compiled",
            result.Seasons.Length > 0 && Math.Abs(result.Seasons[0].SeasonPhase - 0.25f) < 1e-4f,
            $"phase={result.Seasons.FirstOrDefault()?.SeasonPhase}");

        Check("season snow line compiled",
            result.Seasons.Length > 0 && Math.Abs(result.Seasons[0].SnowLineAltitude - 0.66f) < 1e-4f);

        var grassLayer = result.Layers.FirstOrDefault(l => l.BiomeName == "Grassland");
        Check("weather profile applied to matching layer",
            grassLayer != null && Math.Abs(grassLayer.RainChance - 0.55f) < 1e-4f,
            $"rain={grassLayer?.RainChance}");
        Check("weather storm chance applied",
            grassLayer != null && Math.Abs(grassLayer.StormChance - 0.08f) < 1e-4f);

        Check("flora bush density on layer",
            grassLayer != null && Math.Abs(grassLayer.BushDensity - 0.45f) < 1e-4f,
            $"bush={grassLayer?.BushDensity}");
        Check("flora grass density on layer",
            grassLayer != null && Math.Abs(grassLayer.VegetationDensity - 0.7f) < 1e-4f);

        Check("deer fauna layer compiled with mask",
            result.FaunaLayers.Any(f =>
                f.SpeciesId == "Deer"
                && f.TargetBiome == "Grassland"
                && f.BiomeMask.Contains("Forest", StringComparison.OrdinalIgnoreCase)));

        Check("cloud type Stratus compiled",
            result.CloudLayers.Length > 0
            && string.Equals(result.CloudLayers[0].CloudType, "Stratus", StringComparison.OrdinalIgnoreCase));

        Check("wetland flood depth compiled",
            result.Wetlands.Length > 0 && Math.Abs(result.Wetlands[0].FloodDepth - 2.5f) < 1e-4f);

        Check("Life output port connected", result.HasLifePort && result.Recipe.Life.Connected);
        Check("Scatter output port connected", result.HasScatterPort && result.Recipe.Scatter.Connected);
        Check("Atmosphere output port connected", result.HasAtmospherePort && result.Recipe.Atmosphere.Connected);

        Check("scatter recipe compiled", result.ScatterLayers.Length > 0);
        Check("underwater recipe compiled", result.UnderwaterLife.Length > 0);
        Check("vein recipe compiled",
            result.ResourceVeins.Any(v => string.Equals(v.ResourceId, "Iron", StringComparison.OrdinalIgnoreCase)));

        // Wetland flood dip against a single-biome map (always Grassland).
        var cfg = new PlanetConfig
        {
            Radius = 1000f,
            Wetlands = result.Wetlands,
            Biomes = new[]
            {
                new BiomeDefinition
                {
                    Name = "Grassland", BiomeIndex = 0,
                    MinAltitude = 0f, MaxAltitude = 1f,
                    MinTemperature = 0f, MaxTemperature = 1f,
                    MinMoisture = 0f, MaxMoisture = 1f,
                },
            }
        };
        var map = new BiomeMap(42, cfg.Biomes, altitudeSeaLevel: 0f, altitudeMaxHeight: 1f, heightAmplitudeRef: 50f);
        float baseH = 20f;
        var equator = SN.Vector3.Normalize(new SN.Vector3(1f, 0f, 0f));
        float dipped = PlanetSurfaceUtility.ApplyWetlandFloodDip(cfg, equator, baseH, map);
        Check("wetland flood dips crust", dipped < baseH - 0.1f, $"base={baseH} dipped={dipped}");
        Check("wetland flood amount ≈ FloodDepth", Math.Abs((baseH - dipped) - 2.5f) < 0.15f,
            $"delta={baseH - dipped}");

        // ──  Registry, CellularNoise, CompiledScalarGraph, all 30 new nodes ──
        Check("registry has 73 addable + Output = 74",
            BiomeNodeRegistry.Addable.Count == 73 && BiomeNodeRegistry.All.Count == 74,
            $"addable={BiomeNodeRegistry.Addable.Count} all={BiomeNodeRegistry.All.Count}");
        Check("registry search finds MountainRange",
            BiomeNodeRegistry.Search("mountain").Any(d => d.TypeName == "MountainRange"));
        Check("registry search finds CellularNoise by voronoi tag",
            BiomeNodeRegistry.Search("voronoi").Any(d => d.TypeName == "CellularNoise"));
        Check("registry search finds ValueNoise",
            BiomeNodeRegistry.Search("value").Any(d => d.TypeName == "ValueNoise"));
        Check("registry search finds CurlNoise by flow tag",
            BiomeNodeRegistry.Search("flow").Any(d => d.TypeName == "CurlNoise"));

        var cellNoise = new CellularNoise(12345);
        var (e1, e2, eh) = cellNoise.Sample3D(1.3f, -2.7f, 4.1f, 0.85f, CellularDistanceMode.Euclidean);
        var (e1b, e2b, ehb) = cellNoise.Sample3D(1.3f, -2.7f, 4.1f, 0.85f, CellularDistanceMode.Euclidean);
        var (m1, m2, _) = cellNoise.Sample3D(1.3f, -2.7f, 4.1f, 0.85f, CellularDistanceMode.Manhattan);
        var (c1, c2, _) = cellNoise.Sample3D(1.3f, -2.7f, 4.1f, 0.85f, CellularDistanceMode.Chebyshev);
        Check("CellularNoise deterministic & F2 >= F1",
            e1 == e1b && e2 == e2b && eh == ehb && e2 >= e1 && m2 >= m1 && c2 >= c1 && e1 >= 0f);

        // graph compile, validate, CompiledScalarGraph, and JSON round-trip
        var g2 = BiomeGraph.CreateDefault();
        var out2 = g2.OutputNode!;

        var cellNode = g2.AddNode<BiomeCellularNoiseNode>();
        cellNode.Frequency = 0.008f; cellNode.Jitter = 0.8f; cellNode.DistanceMode = CellularDistanceMode.Manhattan;

        var remap = g2.AddNode<BiomeRemapNode>();
        remap.InMin = 0f; remap.InMax = 1f; remap.OutMin = 0.2f; remap.OutMax = 0.9f;

        var curve = g2.AddNode<BiomeCurveNode>();
        curve.Mode = "S-Curve"; curve.Parameter = 2f;

        var clamp = g2.AddNode<BiomeClampNode>();
        clamp.Min = 0.1f; clamp.Max = 0.95f;

        var invert = g2.AddNode<BiomeInvertNode>();
        invert.SignedMode = false;

        var smooth = g2.AddNode<BiomeSmoothstepNode>();
        smooth.Edge0 = 0.15f; smooth.Edge1 = 0.85f;

        var hBand = g2.AddNode<BiomeHeightBandNode>();
        hBand.MinAltitude = 0.2f; hBand.MaxAltitude = 0.8f; hBand.Falloff = 0.1f;

        var slopeCurv = g2.AddNode<BiomeCurvatureSlopeNode>();
        slopeCurv.SampleRadius = 0.015f; slopeCurv.SlopeScale = 1.2f; slopeCurv.CurvatureScale = 1.5f;

        var merge = g2.AddNode<BiomeGraphMergeNode>();
        merge.Channel = "Height"; merge.BlendMode = "Add";

        var mountain = g2.AddNode<BiomeMountainRangeNode>();
        mountain.Height = 125f; mountain.Frequency = 0.0025f; mountain.Sharpness = 2.0f; mountain.RidgeCount = 3;

        var canyon = g2.AddNode<BiomeCanyonNode>();
        canyon.Depth = 48f; canyon.Width = 0.05f; canyon.TerraceSteps = 4;

        var plateau = g2.AddNode<BiomePlateauNode>();
        plateau.Height = 60f; plateau.TopFlatness = 0.9f; plateau.Threshold = 0.55f;

        var terrace = g2.AddNode<BiomeTerraceNode>();
        terrace.StepCount = 6; terrace.Sharpness = 0.8f; terrace.MinAltitude = 0.15f; terrace.MaxAltitude = 0.85f;

        var archipelago = g2.AddNode<BiomeArchipelagoNode>();
        archipelago.IslandScale = 0.015f; archipelago.Density = 0.65f; archipelago.MaxHeight = 42f; archipelago.AtollRingBias = 0.4f;

        var dunes = g2.AddNode<BiomeSandDunesNode>();
        dunes.Amplitude = 8f; dunes.Wavelength = 0.03f; dunes.TargetBiome = "Desert";

        var glacier = g2.AddNode<BiomeGlacierNode>();
        glacier.Depth = 38f; glacier.MinLatitude = 0.55f; glacier.FjordCarveDepth = 24f;

        var tectonic = g2.AddNode<BiomeTectonicPlatesNode>();
        tectonic.PlateCount = 12; tectonic.BoundaryWidth = 0.1f; tectonic.UpliftHeight = 70f; tectonic.TrenchDepth = 50f;

        var existingHeight = g2.Nodes.OfType<BiomeHeightNode>().First();
        g2.Connect(cellNode.Outputs[0], remap.Inputs[0]);
        g2.Connect(remap.Outputs[0], curve.Inputs[0]);
        g2.Connect(curve.Outputs[0], clamp.Inputs[0]);
        g2.Connect(clamp.Outputs[0], invert.Inputs[0]);
        g2.Connect(invert.Outputs[0], smooth.Inputs[0]);
        g2.Connect(smooth.Outputs[0], mountain.Inputs[0]); // Mask into MountainRange!
        g2.Connect(hBand.Outputs[0], plateau.Inputs[0]);   // Mask into Plateau!
        g2.Connect(existingHeight.Outputs[0], slopeCurv.Inputs[0]);
        g2.Connect(slopeCurv.Outputs[0], canyon.Inputs[0]);
        g2.Connect(existingHeight.Outputs[0], merge.Inputs[0]);
        g2.Connect(mountain.Outputs[0], merge.Inputs[1]);
        g2.Connect(canyon.Outputs[0], merge.Inputs[2]);
        g2.Connect(plateau.Outputs[0], merge.Inputs[3]);
        g2.Connect(merge.Outputs[0], terrace.Inputs[0]);
        g2.Connect(terrace.Outputs[0], out2.Inputs[0]);
        g2.Connect(glacier.Outputs[1], out2.FindInput("Water")!);

        var warnings2 = g2.Validate();
        Check(" GraphMerge validates cleanly",
            !warnings2.Any(w => w.Contains("Error:", StringComparison.OrdinalIgnoreCase)),
            string.Join("; ", warnings2));

        var res2 = g2.Compile();
        Check("CompiledScalarGraph compiled with height & node masks",
            res2.ScalarGraph != null
            && res2.HeightProgramSlot >= 0
            && res2.NodeMaskSlots.ContainsKey(mountain.Id)
            && res2.NodeMaskSlots.ContainsKey(plateau.Id));

        Check("All 8 landform tables compiled",
            res2.MountainRanges.Length == 1
            && res2.Canyons.Length == 1
            && res2.Plateaus.Length == 1
            && res2.Terraces.Length == 1
            && res2.Archipelagos.Length == 1
            && res2.SandDunes.Length == 1
            && res2.Glaciers.Length == 1
            && res2.TectonicPlates.Length == 1);

        // RecipeHash changes when a landform property changes
        ulong hashBefore = res2.RecipeHash;
        mountain.Height = 155f;
        var res2Modified = g2.Compile();
        Check("RecipeHash updates on landform parameter change", res2Modified.RecipeHash != hashBefore);
        mountain.Height = 125f;

        // JSON round-trip test for all 17 new nodes
        string tmpFile = Path.Combine(Path.GetTempPath(), $"biome_p12_{Guid.NewGuid():N}.biomegraph");
        try
        {
            g2.SaveToFile(tmpFile);
            var reloaded = BiomeGraph.LoadFromFile(tmpFile);
            Check("JSON round-trip preserves all node counts & connections",
                reloaded.Nodes.Count == g2.Nodes.Count && reloaded.Connections.Count == g2.Connections.Count,
                $"nodes {reloaded.Nodes.Count}/{g2.Nodes.Count}, conns {reloaded.Connections.Count}/{g2.Connections.Count}");
            var rMountain = reloaded.Nodes.OfType<BiomeMountainRangeNode>().FirstOrDefault();
            var rMerge = reloaded.Nodes.OfType<BiomeGraphMergeNode>().FirstOrDefault();
            var rTectonic = reloaded.Nodes.OfType<BiomeTectonicPlatesNode>().FirstOrDefault();
            Check("JSON round-trip preserves properties",
                rMountain != null && Math.Abs(rMountain.Height - 125f) < 1e-4f
                && rMerge != null && rMerge.Channel == "Height"
                && rTectonic != null && rTectonic.PlateCount == 12);
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }

        // Runtime PlanetSurfaceUtility & BiomeMap landform tests
        var cfg2 = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            GeologyNoise = new SimplexNoise(42 + 11000),
            GeologyCellular = new CellularNoise(42 + 11500),
            ScalarGraph = res2.ScalarGraph,
            HeightProgramSlot = res2.HeightProgramSlot,
            NodeMaskSlots = res2.NodeMaskSlots,
            Continents = new[] { new ContinentRecipe { NodeId = "c0", Frequency = 0.0015f, Threshold = 0.48f, Strength = 1f } },
            MountainRanges = res2.MountainRanges,
            Canyons = res2.Canyons,
            Plateaus = res2.Plateaus,
            Terraces = res2.Terraces,
            Archipelagos = res2.Archipelagos,
            SandDunes = res2.SandDunes,
            Glaciers = res2.Glaciers,
            TectonicPlates = res2.TectonicPlates,
            RainShadowStrength = 0.65f,
            Biomes = BiomeDefinition.AllPresets,
        };
        float sampledMask = PlanetSurfaceUtility.SampleNodeMask(cfg2, plateau.Id, equator, 0.5f);
        float unmasked = PlanetSurfaceUtility.SampleNodeMask(cfg2, "nonexistent", equator, 0.5f);
        Check("SampleNodeMask returns valid [0,1] mask & 1f when unmasked",
            sampledMask > 0.5f && sampledMask <= 1f && Math.Abs(unmasked - 1f) < 1e-5f,
            $"masked={sampledMask:F3} unmasked={unmasked:F3}");

        var map2 = new BiomeMap(42, cfg2.Biomes);
        map2.BindClimateCoupling(cfg2);
        bool anyLandformDelta = false;
        bool anyArchipelagoRaisedOcean = false;
        var cfgNoArch = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            GeologyNoise = cfg2.GeologyNoise,
            Continents = cfg2.Continents,
        };
        for (int i = 0; i < 64; i++)
        {
            float lat = -1.2f + i * (2.4f / 63f);
            float lon = i * 0.73f;
            var dir = SN.Vector3.Normalize(new SN.Vector3(
                MathF.Cos(lat) * MathF.Cos(lon),
                MathF.Sin(lat),
                MathF.Cos(lat) * MathF.Sin(lon)));
            float hPlain = PlanetSurfaceUtility.ApplyGraphGeology(cfgNoArch, dir, 15f, map2);
            float hLandforms = PlanetSurfaceUtility.ApplyGraphGeology(cfg2, dir, 15f, map2);
            if (MathF.Abs(hLandforms - hPlain) > 1f)
                anyLandformDelta = true;
            float baseL = PlanetSurfaceUtility.SampleContinentLand(cfgNoArch, dir);
            float archL = PlanetSurfaceUtility.SampleContinentLand(cfg2, dir);
            if (baseL < 0.45f && archL > baseL + 0.05f)
                anyArchipelagoRaisedOcean = true;
        }
        Check(" landforms modify terrain height", anyLandformDelta);
        Check("Archipelago raises SampleContinentLand in oceans", anyArchipelagoRaisedOcean);

        // Verify MountainRange feeds rain-shadow moisture reduction in BiomeMap
        var cfgNoMtn = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            GeologyNoise = cfg2.GeologyNoise,
            RainShadowStrength = 0.65f,
            Biomes = BiomeDefinition.AllPresets,
        };
        var mapNoMtn = new BiomeMap(42, cfgNoMtn.Biomes);
        mapNoMtn.BindClimateCoupling(cfgNoMtn);
        bool anyRainShadowDiff = false;
        for (int i = 0; i < 48; i++)
        {
            float a = i * 0.13f;
            var dir = SN.Vector3.Normalize(new SN.Vector3(MathF.Cos(a), MathF.Sin(a * 0.7f) * 0.5f, MathF.Sin(a)));
            float mWith = map2.GetMoisture(dir, 0.5f);
            float mWithout = mapNoMtn.GetMoisture(dir, 0.5f);
            if (mWith < mWithout - 0.005f) { anyRainShadowDiff = true; break; }
        }
        Check("MountainRange feeds BiomeMap orographic rain shadow", anyRainShadowDiff);

        // ──  Checks: 13 runtime-wired Hydrology/Cave/Ecosystem/Visual/Physics/Audio nodes ──
        var g34 = BiomeGraph.CreateDefault();
        var out34 = g34.OutputNode!;

        var wfSpring = g34.AddNode<BiomeWaterfallSpringNode>();
        wfSpring.MinAltitude = 0.45f; wfSpring.SpringDensity = 0.4f; wfSpring.PlungePoolDepth = 10f; wfSpring.MistIntensity = 0.9f;

        var geyser = g34.AddNode<BiomeGeyserNode>();
        geyser.Density = 0.35f; geyser.BasinRadius = 0.02f; geyser.PoolDepth = 4f; geyser.TargetBiome = "";

        var lavaRiver = g34.AddNode<BiomeLavaRiverNode>();
        lavaRiver.Width = 0.08f; lavaRiver.Depth = 7f; lavaRiver.Frequency = 0.004f; lavaRiver.TargetBiome = ""; lavaRiver.BankCharWidth = 0.14f;

        var coralReef = g34.AddNode<BiomeCoralReefNode>();
        coralReef.MinDepth = 1f; coralReef.MaxDepth = 22f; coralReef.ShelfRaise = 5f; coralReef.CoralDensity = 0.75f; coralReef.FishBoost = 1.6f;

        var caveBiome = g34.AddNode<BiomeCaveBiomeNode>();
        caveBiome.CaveBiomeName = "CrystalCavern"; caveBiome.MinDepth = 20f; caveBiome.MaxDepth = 160f;
        caveBiome.CavernScale = 1.6f; caveBiome.TunnelFrequency = 0.0045f; caveBiome.Openness = 0.95f;

        var ecotone = g34.AddNode<BiomeEcotoneNode>();
        ecotone.BiomeA = "Forest"; ecotone.BiomeB = "Grassland"; ecotone.EdgeNoiseAmp = 0.14f; ecotone.BlendSharpness = 2.2f;

        var landmark = g34.AddNode<BiomeLandmarkPoiNode>();
        landmark.PoiId = "AncientRuins"; landmark.MaxCount = 8; landmark.FlattenRadius = 22f; landmark.Scale = 1.25f;

        var clearing = g34.AddNode<BiomeClearingNode>();
        clearing.TargetBiome = ""; clearing.Frequency = 0.015f; clearing.ClearingSize = 0.55f; clearing.KeepGrass = true;

        var snowDrift = g34.AddNode<BiomeSnowDriftNode>();
        snowDrift.SnowLineAltitude = 0.62f; snowDrift.DriftDepth = 3.2f; snowDrift.MaxSlopeDeg = 35f;

        var rings = g34.AddNode<BiomePlanetaryRingsNode>();
        rings.InnerRadiusMul = 1.4f; rings.OuterRadiusMul = 2.4f; rings.TiltDeg = 26f; rings.Opacity = 0.78f;

        var aurora = g34.AddNode<BiomeAuroraNode>();
        aurora.MinLatitude = 0.65f; aurora.Intensity = 0.9f; aurora.Speed = 0.4f;

        var physics = g34.AddNode<BiomePlanetPhysicsNode>();
        physics.SurfaceGravity = 3.72f; physics.AirDragMultiplier = 0.45f; physics.JumpHeightScale = 1.8f;

        var soundscape = g34.AddNode<BiomeAmbientSoundscapeNode>();
        soundscape.TargetBiome = "Forest"; soundscape.Volume = 0.6f; soundscape.CrossfadeSeconds = 3f;

        var wm1 = g34.AddNode<BiomeWaterMergeNode>();
        var wm2 = g34.AddNode<BiomeWaterMergeNode>();
        var wm3 = g34.AddNode<BiomeWaterMergeNode>();
        g34.Connect(wfSpring.Outputs[0], wm1.Inputs[0]);
        g34.Connect(geyser.Outputs[1], wm1.Inputs[1]);
        g34.Connect(lavaRiver.Outputs[0], wm2.Inputs[0]);
        g34.Connect(coralReef.Outputs[0], wm2.Inputs[1]);
        g34.Connect(wm1.Outputs[0], wm3.Inputs[0]);
        g34.Connect(wm2.Outputs[0], wm3.Inputs[1]);
        g34.Connect(wm3.Outputs[0], out34.FindInput("Water")!);

        var caveMerge = g34.Nodes.OfType<BiomeCaveNode>().FirstOrDefault();
        if (caveMerge != null)
        {
            g34.Connect(caveMerge.Outputs[0], caveBiome.Inputs[0]);
            g34.Connect(caveBiome.Outputs[0], out34.FindInput("CaveMask")!);
        }

        var lifeMerge = g34.AddNode<BiomeGraphMergeNode>();
        lifeMerge.Channel = "Life";
        g34.Connect(coralReef.Outputs[1], lifeMerge.Inputs[0]);
        g34.Connect(landmark.Outputs[1], lifeMerge.Inputs[1]);
        g34.Connect(clearing.Outputs[0], lifeMerge.Inputs[2]);
        g34.Connect(soundscape.Outputs[0], lifeMerge.Inputs[3]);
        g34.Connect(lifeMerge.Outputs[0], out34.FindInput("Life")!);

        g34.Connect(landmark.Outputs[0], out34.FindInput("Scatter")!);

        var atmoMerge = g34.AddNode<BiomeGraphMergeNode>();
        atmoMerge.Channel = "Atmosphere";
        g34.Connect(rings.Outputs[0], atmoMerge.Inputs[0]);
        g34.Connect(aurora.Outputs[0], atmoMerge.Inputs[1]);
        g34.Connect(physics.Outputs[0], atmoMerge.Inputs[2]);
        g34.Connect(atmoMerge.Outputs[0], out34.FindInput("Atmosphere")!);

        var warnings34 = g34.Validate();
        Check("graph validates with 0 errors",
            !warnings34.Any(w => w.Contains("Error:", StringComparison.OrdinalIgnoreCase)),
            string.Join("; ", warnings34));

        var res34 = g34.Compile();
        Check("All 13 recipe tables compiled",
            res34.WaterfallSprings.Length == 1
            && res34.Geysers.Length == 1
            && res34.LavaRivers.Length == 1
            && res34.CoralReefs.Length == 1
            && res34.CaveBiomes.Length == 1
            && res34.Ecotones.Length == 1
            && res34.LandmarkPois.Length == 1
            && res34.Clearings.Length == 1
            && res34.SnowDrifts.Length == 1
            && res34.PlanetaryRings.Length == 1
            && res34.Auroras.Length == 1
            && res34.PlanetPhysics.Length == 1
            && res34.AmbientSoundscapes.Length == 1);

        // RecipeHash sensitivity on parameter change
        ulong hash34 = res34.RecipeHash;
        physics.SurfaceGravity = 1.62f;
        Check("RecipeHash updates on property change", g34.Compile().RecipeHash != hash34);
        physics.SurfaceGravity = 3.72f;

        // JSON round-trip for all 13 nodes
        string tmp34 = Path.Combine(Path.GetTempPath(), $"biome_p34_{Guid.NewGuid():N}.biomegraph");
        try
        {
            g34.SaveToFile(tmp34);
            var rel34 = BiomeGraph.LoadFromFile(tmp34);
            Check("JSON round-trip preserves node & connection counts",
                rel34.Nodes.Count == g34.Nodes.Count && rel34.Connections.Count == g34.Connections.Count,
                $"nodes {rel34.Nodes.Count}/{g34.Nodes.Count}, conns {rel34.Connections.Count}/{g34.Connections.Count}");
            var rPhys = rel34.Nodes.OfType<BiomePlanetPhysicsNode>().FirstOrDefault();
            var rRings = rel34.Nodes.OfType<BiomePlanetaryRingsNode>().FirstOrDefault();
            var rAurora = rel34.Nodes.OfType<BiomeAuroraNode>().FirstOrDefault();
            var rCaveB = rel34.Nodes.OfType<BiomeCaveBiomeNode>().FirstOrDefault();
            Check("JSON round-trip preserves properties",
                rPhys != null && MathF.Abs(rPhys.SurfaceGravity - 3.72f) < 1e-3f
                && rRings != null && MathF.Abs(rRings.OuterRadiusMul - 2.4f) < 1e-3f
                && rAurora != null && MathF.Abs(rAurora.Intensity - 0.9f) < 1e-3f
                && rCaveB != null && rCaveB.CaveBiomeName == "CrystalCavern");
        }
        finally
        {
            try { if (File.Exists(tmp34)) File.Delete(tmp34); } catch { }
        }

        // Runtime checks for LavaRiver, CaveBiome, CoralReef, Clearing, LandmarkPOI, PlanetPhysics, Aurora, PlanetaryRings
        var cfg34 = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            GeologyNoise = new SimplexNoise(42 + 11000),
            GeologyCellular = new CellularNoise(42 + 11500),
            WaterfallSprings = res34.WaterfallSprings,
            Geysers = res34.Geysers,
            LavaRivers = res34.LavaRivers,
            CoralReefs = res34.CoralReefs,
            CaveBiomes = res34.CaveBiomes,
            Ecotones = res34.Ecotones,
            LandmarkPois = res34.LandmarkPois,
            Clearings = res34.Clearings,
            SnowDrifts = res34.SnowDrifts,
            PlanetaryRings = res34.PlanetaryRings,
            Auroras = res34.Auroras,
            PlanetPhysics = res34.PlanetPhysics,
            AmbientSoundscapes = res34.AmbientSoundscapes,
            Biomes = BiomeDefinition.AllPresets,
        };
        var map34 = new BiomeMap(42, cfg34.Biomes);
        map34.BindClimateCoupling(cfg34);

        bool foundLavaRiver = false;
        bool foundClearing = false;
        bool keepGrassOut = false;
        for (int i = 0; i < 128; i++)
        {
            float lat = -1.2f + i * (2.4f / 127f);
            float lon = i * 0.61f;
            var dir = SN.Vector3.Normalize(new SN.Vector3(MathF.Cos(lat) * MathF.Cos(lon), MathF.Sin(lat), MathF.Cos(lat) * MathF.Sin(lon)));
            if (!foundLavaRiver && PlanetSurfaceUtility.SampleLavaRiverMask(cfg34, dir, map34) > 0.15f)
            {
                var ws = PlanetWaterSampler.SampleWaterSurface(dir, cfg34, map34, 1005f, null, null, _ => 0);
                if (ws.Kind == PlanetWaterKind.Lava)
                    foundLavaRiver = true;
            }
            if (!foundClearing && PlanetSurfaceUtility.SampleClearingMask(cfg34, dir, map34, out bool kg) > 0.25f)
            {
                foundClearing = true;
                keepGrassOut = kg;
            }
        }
        Check("LavaRiver mask & PlanetWaterKind.Lava sampling works", foundLavaRiver);
        Check("Clearing mask & KeepGrass works", foundClearing && keepGrassOut);

        CrustCaveSampler.SampleCaveBiomeModifiers(cfg34, map34, equator, 80f, out float cFreq, out float cScale, out float cOpen);
        Check("CaveBiome modulates tunnel frequency, cavern scale & openness",
            cFreq > 1.1f && cScale > 1.2f && cOpen > 1.1f,
            $"freq={cFreq:F2} scale={cScale:F2} open={cOpen:F2}");

        var cfgNoReef = new PlanetConfig { Radius = 1000f, Seed = 42, GeologyNoise = cfg34.GeologyNoise };
        bool reefRaisedShelf = false;
        for (int i = 0; i < 64; i++)
        {
            float a = i * 0.21f;
            var dir = SN.Vector3.Normalize(new SN.Vector3(MathF.Cos(a), MathF.Sin(a * 0.5f) * 0.4f, MathF.Sin(a)));
            float hNo = PlanetSurfaceUtility.ApplyGraphGeology(cfgNoReef, dir, -6f, map34);
            float hReef = PlanetSurfaceUtility.ApplyGraphGeology(cfg34, dir, -6f, map34);
            if (hReef > hNo + 0.1f) { reefRaisedShelf = true; break; }
        }
        Check("CoralReef raises shallow ocean shelf", reefRaisedShelf);

        var poiAnchors = PlanetSurfaceUtility.GetLandmarkPoiAnchors(cfg34, res34.LandmarkPois[0], 0);
        Check("LandmarkPOI deterministic anchors generated", poiAnchors.Length == 8);

        float gravSample = cfg34.SampleSurfaceGravity(equator, 0.5f, map34);
        float dragSample = cfg34.SampleAirDragMultiplier(equator, 0.5f, map34);
        float jumpSample = cfg34.SampleJumpHeightScale(equator, 0.5f, map34);
        float defaultGrav = cfgNoReef.SampleSurfaceGravity(equator, 0.5f, map34);
        Check("PlanetPhysics samples gravity/drag/jump & defaults to 9.81",
            MathF.Abs(gravSample - 3.72f) < 0.05f
            && MathF.Abs(dragSample - 0.45f) < 0.05f
            && MathF.Abs(jumpSample - 1.8f) < 0.05f
            && MathF.Abs(defaultGrav - 9.81f) < 0.01f,
            $"g={gravSample:F2} drag={dragSample:F2} jump={jumpSample:F2}");

        Check("Aurora & PlanetaryRings recipes compiled with valid parameters",
            res34.Auroras[0].Intensity > 0.8f && res34.PlanetaryRings[0].OuterRadiusMul > res34.PlanetaryRings[0].InnerRadiusMul);

        sb.AppendLine(fail == 0 ? "All biome graph smoke checks passed." : $"{fail} check(s) failed.");
        return sb.ToString();
    }
}
