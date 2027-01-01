#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Game_Engine.Core.Biome.Graph;

/// <summary>Metadata descriptor for a registered biome graph node type.</summary>
public sealed record BiomeNodeDescriptor(
    string TypeName,
    string DisplayName,
    string Category,
    string Description,
    string BodyColorHex,
    string HeaderColorHex,
    Func<BiomeNode> Factory,
    string[] SearchTags);

/// <summary>
/// Central catalog of all biome graph node types (serialization names, editor categories,
/// colors, descriptions, search tags, and factories).
/// </summary>
public static class BiomeNodeRegistry
{
    public const string CatCore = "Core & Inputs";
    public const string CatMath = "Math & Shaping";
    public const string CatNoise = "Noise & Masks";
    public const string CatLandforms = "Landforms & Geology";
    public const string CatWater = "Water & Hydrology";
    public const string CatClimate = "Climate & Weather";
    public const string CatLife = "Life & Ecosystems";
    public const string CatAtmosphere = "Atmosphere & Weather";
    public const string CatUtilities = "Utilities";

    public static readonly string[] CategoryOrder =
    {
        CatCore,
        CatMath,
        CatNoise,
        CatLandforms,
        CatWater,
        CatClimate,
        CatLife,
        CatAtmosphere,
        CatUtilities,
    };

    static readonly List<BiomeNodeDescriptor> s_all = new(64);
    static readonly List<BiomeNodeDescriptor> s_addable = new(64);
    static readonly Dictionary<string, BiomeNodeDescriptor> s_byTypeName = new(StringComparer.Ordinal);
    static readonly Dictionary<Type, BiomeNodeDescriptor> s_byClrType = new();

    static BiomeNodeRegistry()
    {
        // ── Core & Inputs ──
        Register<BiomeCoordinateNode>("Coordinate", "Coordinate", CatCore,
            "Outputs spherical coordinates: Latitude, Longitude, Altitude, and SphereDir.",
            "#2D2D44", "#404060", () => new BiomeCoordinateNode(),
            "coords", "lat", "lon", "position", "sphere");

        Register<BiomeHeightNode>("Height", "Height", CatCore,
            "Combines base height and scaled noise amplitude into raw terrain height.",
            "#2D2D44", "#404060", () => new BiomeHeightNode(),
            "elevation", "amplitude", "terrain");

        Register<BiomeAltitudeNode>("Altitude", "Altitude", CatCore,
            "Normalizes raw terrain height above sea level into [0, 1] altitude.",
            "#2D4444", "#406666", () => new BiomeAltitudeNode(),
            "elevation", "sea", "normalize");

        Register<BiomeSlopeNode>("Slope", "Slope", CatCore,
            "Computes surface slope angle from a normal vector.",
            "#44442D", "#666640", () => new BiomeSlopeNode(),
            "steep", "angle", "normal");

        Register<BiomeSelectNode>("BiomeSelect", "Biome Select", CatCore,
            "Classifies biomes using Temperature, Moisture, and Altitude climate boxes.",
            "#2D2D44", "#404060", () => new BiomeSelectNode(),
            "whittaker", "classifier", "biome");

        Register<BiomeLayerNode>("BiomeLayer", "Biome Layer", CatCore,
            "Defines a biome surface material, climate box, noise profile, water, vegetation, and weather.",
            "#2D4430", "#406640", () => new BiomeLayerNode(),
            "material", "texture", "albedo", "surface", "biome");

        Register<BiomeOutputNode>("Output", "Output", CatCore,
            "Terminal planet graph output collecting height, caves, biome layers, water, climate, life, scatter, and atmosphere.",
            "#443344", "#664466", () => new BiomeOutputNode(),
            includeInAddable: false, "terminal", "planet");

        // ── Math & Shaping ──
        Register<BiomeBlendNode>("Blend", "Blend", CatMath,
            "Linearly interpolates between inputs A and B using Weight.",
            "#2D2D44", "#404060", () => new BiomeBlendNode(),
            "lerp", "mix", "interpolate");

        Register<BiomeMathNode>("Math", "Math", CatMath,
            "Performs Add, Subtract, Multiply, Divide, Clamp, Smoothstep, Remap, Min, or Max on two floats.",
            "#2D2D44", "#404060", () => new BiomeMathNode(),
            "add", "sub", "mul", "div", "min", "max", "arithmetic");

        Register<BiomeRemapNode>("Remap", "Remap", CatMath,
            "Maps a value linearly from [InMin, InMax] to [OutMin, OutMax] with optional clamping.",
            "#2D3548", "#4A5E8A", () => new BiomeRemapNode(),
            "range", "fit", "scale", "normalize", "map");

        Register<BiomeCurveNode>("Curve", "Curve", CatMath,
            "Shapes a [0, 1] signal with Power, Bias, Gain, EaseIn, EaseOut, S-Curve, or Bell response.",
            "#2D3548", "#4A5E8A", () => new BiomeCurveNode(),
            "power", "bias", "gain", "ease", "bell", "scurve", "gamma", "shape");

        Register<BiomeClampNode>("Clamp", "Clamp", CatMath,
            "Restricts a float signal to the [Min, Max] interval.",
            "#2D3548", "#4A5E8A", () => new BiomeClampNode(),
            "saturate", "limit", "min", "max");

        Register<BiomeInvertNode>("Invert", "Invert", CatMath,
            "Inverts a mask (1 - x) or negates a signed value (-x).",
            "#2D3548", "#4A5E8A", () => new BiomeInvertNode(),
            "one minus", "negate", "flip", "reverse");

        Register<BiomeSmoothstepNode>("Smoothstep", "Smoothstep", CatMath,
            "Hermite smooth transition from 0 at Edge0 to 1 at Edge1.",
            "#2D3548", "#4A5E8A", () => new BiomeSmoothstepNode(),
            "hermite", "threshold", "soft", "fade");

        // ── Noise & Masks ──
        Register<BiomeNoiseNode>("Noise", "Noise", CatNoise,
            "3D fractal Simplex noise supporting FBM, Ridged, and Billow modes.",
            "#2D3344", "#405060", () => new BiomeNoiseNode(),
            "simplex", "fbm", "ridged", "billow", "perlin");

        Register<BiomeCellularNoiseNode>("CellularNoise", "Cellular Noise", CatNoise,
            "3D Worley/Voronoi cellular noise outputting F1, F2-F1 cell borders, and CellId.",
            "#2D3D44", "#406B78", () => new BiomeCellularNoiseNode(),
            "voronoi", "worley", "cells", "cracks", "plates");

        Register<BiomeValueNoiseNode>("ValueNoise", "Value Noise", CatNoise,
            "3D value noise with optional octaves. Cheaper and blockier than simplex Noise.",
            "#2D3640", "#4A6070", () => new BiomeValueNoiseNode(),
            "value", "lattice", "blocky");

        Register<BiomePerlinNoiseNode>("PerlinNoise", "Perlin Noise", CatNoise,
            "3D improved Perlin gradient noise with optional octaves.",
            "#2D3840", "#4A6878", () => new BiomePerlinNoiseNode(),
            "perlin", "gradient", "classic");

        Register<BiomeWhiteNoiseNode>("WhiteNoise", "White Noise", CatNoise,
            "Per-cell hash noise for scatter IDs, dither, and uncorrelated masks.",
            "#333844", "#5A6478", () => new BiomeWhiteNoiseNode(),
            "white", "hash", "dither", "scatter");

        Register<BiomePeriodicNoiseNode>("PeriodicNoise", "Periodic Noise", CatNoise,
            "Tileable 3D value noise that wraps on an integer period.",
            "#2D3A3A", "#4A6A68", () => new BiomePeriodicNoiseNode(),
            "periodic", "tile", "wrap", "repeat");

        Register<BiomeCurlNoiseNode>("CurlNoise", "Curl Noise", CatNoise,
            "Divergence-free 3D curl of simplex noise for flow fields.",
            "#343044", "#685A88", () => new BiomeCurlNoiseNode(),
            "curl", "flow", "wind", "swirl");

        Register<BiomeDomainWarpNode>("DomainWarp", "Domain Warp", CatNoise,
            "Displaces sample coordinates with fractal noise to twist ridges and coastlines.",
            "#44382D", "#886644", () => new BiomeDomainWarpNode(),
            "warp", "distort", "turbulence", "swirl");

        Register<BiomeMaskNode>("Mask", "Mask", CatNoise,
            "Blends two masks using Add, Multiply, Screen, Overlay, or Subtract.",
            "#2D3D3D", "#406060", () => new BiomeMaskNode(),
            "combine", "alpha", "composite");

        Register<BiomeHeightBandNode>("HeightBand", "Height Band", CatNoise,
            "Produces a soft [0, 1] mask active between MinAltitude and MaxAltitude with Falloff.",
            "#2D3D3D", "#406B6B", () => new BiomeHeightBandNode(),
            "altitude", "elevation", "band", "range", "snowline");

        Register<BiomeCurvatureSlopeNode>("SlopeCurvature", "Slope / Curvature", CatNoise,
            "Derives SlopeMask, Convexity (ridges), and Concavity (valleys) from an upstream Height signal.",
            "#3D3D2D", "#787840", () => new BiomeCurvatureSlopeNode(),
            "slope", "curvature", "convex", "concave", "ridge", "valley", "cliff");

        // ── Landforms & Geology ──
        Register<BiomeContinentNode>("Continent", "Continent", CatLandforms,
            "Carves global ocean basins and continental shelves with crisp coastlines.",
            "#44382D", "#886644", () => new BiomeContinentNode(),
            "land", "ocean", "macro", "shelf");

        Register<BiomeMountainRangeNode>("MountainRange", "Mountain Range", CatLandforms,
            "Builds warped ridged alpine mountain ranges and feeds orographic rain shadow.",
            "#4A3A2E", "#966D48", () => new BiomeMountainRangeNode(),
            "alpine", "peaks", "ridges", "orographic", "hills");

        Register<BiomeCanyonNode>("Canyon", "Canyon", CatLandforms,
            "Carves deep meandering steep-walled canyons with optional sedimentary terrace benches.",
            "#4A352A", "#9E5E3E", () => new BiomeCanyonNode(),
            "gorge", "ravine", "chasm", "valley", "carve");

        Register<BiomePlateauNode>("Plateau", "Plateau", CatLandforms,
            "Raises flat-topped mesas and tablelands with steep rims.",
            "#4A3C2E", "#9C7846", () => new BiomePlateauNode(),
            "mesa", "butte", "tableland", "flat");

        Register<BiomeTerraceNode>("Terrace", "Terrace", CatLandforms,
            "Quantizes terrain altitude into stepped benches within an altitude band.",
            "#463B30", "#8E734E", () => new BiomeTerraceNode(),
            "steps", "strata", "benches", "quantize");

        Register<BiomeArchipelagoNode>("Archipelago", "Archipelago", CatLandforms,
            "Raises ocean island chains and ring-shaped atolls so ocean water wraps around them.",
            "#38423C", "#5E8872", () => new BiomeArchipelagoNode(),
            "islands", "atoll", "lagoon", "tropical", "ocean");

        Register<BiomeSandDunesNode>("SandDunes", "Sand Dunes", CatLandforms,
            "Generates wind-aligned asymmetric sand dune ripples targeted to arid biomes.",
            "#4D422B", "#AA8D44", () => new BiomeSandDunesNode(),
            "desert", "dunes", "erg", "wind", "sand");

        Register<BiomeGlacierNode>("Glacier", "Glacier", CatLandforms,
            "Carves U-shaped high-latitude glacial valleys and coastal fjords below sea level.",
            "#2E3F4A", "#568AA8", () => new BiomeGlacierNode(),
            "fjord", "ice", "polar", "valley", "glacial");

        Register<BiomeTectonicPlatesNode>("TectonicPlates", "Tectonic Plates", CatLandforms,
            "Voronoi tectonic plates creating convergent mountain uplifts and subduction trenches.",
            "#483232", "#9A5252", () => new BiomeTectonicPlatesNode(),
            "plates", "voronoi", "trench", "uplift", "fault", "continental");

        Register<BiomeCraterNode>("Crater", "Crater", CatLandforms,
            "Scatters impact craters with sunken bowls and raised rims.",
            "#44382D", "#886644", () => new BiomeCraterNode(),
            "impact", "moon", "meteor", "bowl");

        Register<BiomeVolcanoNode>("Volcano", "Volcano", CatLandforms,
            "Places inland stratovolcano cones with depressed lava-filled calderas.",
            "#44382D", "#886644", () => new BiomeVolcanoNode(),
            "lava", "caldera", "magma", "cone");

        Register<BiomeCliffNode>("Cliff", "Cliff", CatLandforms,
            "Sculpts steep coastal escarpments and rocky headlands along shorelines.",
            "#44382D", "#886644", () => new BiomeCliffNode(),
            "escarpment", "coast", "headland", "bluff");

        Register<BiomeErosionNode>("Erosion", "Erosion", CatLandforms,
            "Applies ridged hydraulic-style surface erosion masks.",
            "#3D2D44", "#604066", () => new BiomeErosionNode(),
            "weathering", "gully", "hydraulic");

        Register<BiomeCaveNode>("Cave", "Cave", CatLandforms,
            "Configures subterranean 3D cave tunnel frequency and carve threshold.",
            "#442D2D", "#604040", () => new BiomeCaveNode(),
            "cavern", "tunnel", "underground", "subterranean");

        Register<BiomeCaveBiomeNode>("CaveBiome", "Cave Biome", CatLandforms,
            "Modulates subterranean cavern scale, tunnel frequency, and openness per depth band.",
            "#4A2D3E", "#8A4A72", () => new BiomeCaveBiomeNode(),
            "crystal", "cavern", "underground", "depth", "subterranean", "ore");

        Register<BiomeSnowDriftNode>("SnowDrift", "Snow Drift", CatLandforms,
            "Adds wind-sculpted snow accumulation on shallow slopes above the snow line.",
            "#344452", "#6A94B8", () => new BiomeSnowDriftNode(),
            "snow", "winter", "drift", "wind", "alpine");

        // ── Water & Hydrology ──
        Register<BiomeWaterBodyNode>("WaterBody", "Water Body", CatWater,
            "Defines an Ocean, Lake, or Pond body with depth colors and shore width.",
            "#2D3A55", "#4060AA", () => new BiomeWaterBodyNode(),
            "ocean", "lake", "pond", "sea", "water");

        Register<BiomeWaterPathNode>("WaterPath", "Water Path", CatWater,
            "Carves meandering rivers or streams with sandy banks flowing toward oceans.",
            "#2D4555", "#4088AA", () => new BiomeWaterPathNode(),
            "river", "stream", "channel", "creek");

        Register<BiomeRiverNode>("River", "River", CatWater,
            "Legacy river channel generator with width, depth, meander, and bank sand.",
            "#2D3D44", "#406066", () => new BiomeRiverNode(),
            "stream", "channel", "water");

        Register<BiomeShoreNode>("Shore", "Shore", CatWater,
            "Overrides shore biome name, width, and beach texture for an upstream water body.",
            "#554D2D", "#AA8840", () => new BiomeShoreNode(),
            "beach", "coast", "sand");

        Register<BiomeWaterMergeNode>("WaterMerge", "Water Merge", CatWater,
            "Combines two water subgraphs (oceans, lakes, rivers, glaciers) into one water stream.",
            "#3D3D55", "#6666AA", () => new BiomeWaterMergeNode(),
            "combine", "union", "hydrology");

        Register<BiomeIceSheetNode>("IceSheet", "Ice Sheet", CatWater,
            "Freezes cold polar water surfaces and raises polar ice shelves.",
            "#2D4050", "#4488AA", () => new BiomeIceSheetNode(),
            "polar", "sea ice", "arctic", "frozen");

        Register<BiomeWetlandNode>("Wetland", "Wetland", CatWater,
            "Floods low-lying marshes, boosts local moisture, and adds reed life.",
            "#2D4050", "#4488AA", () => new BiomeWetlandNode(),
            "marsh", "swamp", "bog", "reeds");

        Register<BiomeWaterfallSpringNode>("WaterfallSpring", "Waterfall Spring", CatWater,
            "Carves highland spring channels and plunge pools with mist emitter anchors.",
            "#2A4458", "#488AB8", () => new BiomeWaterfallSpringNode(),
            "waterfall", "spring", "plunge", "mist", "cascade");

        Register<BiomeGeyserNode>("Geyser", "Geyser", CatWater,
            "Places geothermal mineral basins with travertine rims and periodic steam plumes.",
            "#4A3832", "#A86A4E", () => new BiomeGeyserNode(),
            "geyser", "thermal", "steam", "volcanic", "hazard", "hot spring");

        Register<BiomeLavaRiverNode>("LavaRiver", "Lava River", CatWater,
            "Carves glowing magma channels with charred volcanic banks and clears vegetation.",
            "#522B24", "#C84B2E", () => new BiomeLavaRiverNode(),
            "lava", "magma", "volcanic", "river", "hazard", "char");

        Register<BiomeCoralReefNode>("CoralReef", "Coral Reef", CatWater,
            "Raises shallow coastal shelves, tints tropical ocean water, and boosts coral and fish.",
            "#254C4C", "#3CA8A4", () => new BiomeCoralReefNode(),
            "coral", "reef", "tropical", "ocean", "fish", "shelf");

        // ── Climate & Weather ──
        Register<BiomeTemperatureNode>("Temperature", "Temperature", CatClimate,
            "Computes latitude and noise driven surface temperature in [0, 1].",
            "#2D2D44", "#404060", () => new BiomeTemperatureNode(),
            "heat", "cold", "thermal", "latitude");

        Register<BiomeMoistureNode>("Moisture", "Moisture", CatClimate,
            "Computes procedural humidity/precipitation noise in [0, 1].",
            "#2D2D44", "#404060", () => new BiomeMoistureNode(),
            "humidity", "rain", "wet");

        Register<BiomeClimateNode>("Climate", "Climate", CatClimate,
            "Configures altitude temperature lapse rate, latitude weight, and moisture coupling.",
            "#2D4440", "#448866", () => new BiomeClimateNode(),
            "lapse", "temperature", "moisture");

        Register<BiomeRainShadowNode>("RainShadow", "Rain Shadow", CatClimate,
            "Reduces moisture on the leeward side of mountain ranges and ridges.",
            "#2D4440", "#448866", () => new BiomeRainShadowNode(),
            "orographic", "leeward", "dry", "desert");

        Register<BiomeSeasonNode>("Season", "Season", CatClimate,
            "Controls seasonal growth multiplier, snow-line altitude, and phase offset.",
            "#2D4440", "#448866", () => new BiomeSeasonNode(),
            "winter", "summer", "snowline", "growth");

        Register<BiomeLatitudeBandNode>("LatitudeBand", "Latitude Band", CatClimate,
            "Applies temperature and moisture biases within a latitude belt.",
            "#2D4440", "#448866", () => new BiomeLatitudeBandNode(),
            "equator", "tropics", "polar", "belt", "zone");

        Register<BiomeEcotoneNode>("Ecotone", "Ecotone", CatClimate,
            "Customizes biome border edge noise and blend sharpness between two biomes.",
            "#2B4844", "#48988A", () => new BiomeEcotoneNode(),
            "transition", "border", "blend", "edge", "biome");

        // ── Life & Ecosystems ──
        Register<BiomeFloraLayerNode>("FloraLayer", "Flora Layer", CatLife,
            "Populates grass, bushes, and trees with slope, altitude, and climate filters.",
            "#2D442D", "#448844", () => new BiomeFloraLayerNode(),
            "trees", "grass", "forest", "vegetation", "plants");

        Register<BiomeScatterLayerNode>("ScatterLayer", "Scatter Layer", CatLife,
            "Distributes surface rocks, debris, and environmental props.",
            "#3D3D2D", "#888844", () => new BiomeScatterLayerNode(),
            "rocks", "boulders", "debris", "props");

        Register<BiomeFaunaLayerNode>("FaunaLayer", "Fauna Layer", CatLife,
            "Spawns biome-filtered wildlife herds and species.",
            "#2D442D", "#448844", () => new BiomeFaunaLayerNode(),
            "animals", "creatures", "wildlife", "deer");

        Register<BiomeUnderwaterLifeNode>("UnderwaterLife", "Underwater Life", CatLife,
            "Spawns kelp, coral, and fish within ocean depth bands.",
            "#2D442D", "#448844", () => new BiomeUnderwaterLifeNode(),
            "kelp", "coral", "fish", "marine", "aquatic");

        Register<BiomeResourceVeinNode>("ResourceVein", "Resource Vein", CatLife,
            "Places minable mineral and ore deposits with optional cave bias.",
            "#2D442D", "#448844", () => new BiomeResourceVeinNode(),
            "ore", "mineral", "mining", "iron", "crystal");

        Register<BiomeLandmarkPoiNode>("LandmarkPOI", "Landmark POI", CatLife,
            "Scatters deterministic landmark prefabs with smoothly flattened terrain pads.",
            "#463D2C", "#A08546", () => new BiomeLandmarkPoiNode(),
            "poi", "ruins", "landmark", "prefab", "structure", "flatten");

        Register<BiomeClearingNode>("Clearing", "Clearing", CatLife,
            "Opens natural glades and clearings inside forested biomes while optionally keeping grass.",
            "#324A2E", "#5CA04E", () => new BiomeClearingNode(),
            "glade", "meadow", "clearing", "trees", "forest");

        Register<BiomeAmbientSoundscapeNode>("AmbientSoundscape", "Ambient Soundscape", CatLife,
            "Crossfades biome-specific day, night, and underwater ambient audio loops.",
            "#2D424A", "#4A8CA4", () => new BiomeAmbientSoundscapeNode(),
            "audio", "sound", "ambient", "music", "day", "night", "underwater");

        // ── Atmosphere & Weather ──
        Register<BiomeAtmosphereNode>("Atmosphere", "Atmosphere", CatAtmosphere,
            "Sets atmospheric scattering preset, Rayleigh/Mie strength, height, and day length.",
            "#2D3544", "#446688", () => new BiomeAtmosphereNode(),
            "sky", "rayleigh", "mie", "scattering", "day");

        Register<BiomeWeatherProfileNode>("WeatherProfile", "Weather Profile", CatAtmosphere,
            "Defines rain, snow, storm probabilities, wind, cloud, and fog biases for matching biomes.",
            "#2D3544", "#446688", () => new BiomeWeatherProfileNode(),
            "rain", "snow", "storm", "wind", "fog");

        Register<BiomeCloudLayerNode>("CloudLayer", "Cloud Layer", CatAtmosphere,
            "Configures planetary cloud deck coverage, density, altitude, and cloud type.",
            "#2D3544", "#446688", () => new BiomeCloudLayerNode(),
            "clouds", "cumulus", "stratus", "sky");

        Register<BiomePlanetaryRingsNode>("PlanetaryRings", "Planetary Rings", CatAtmosphere,
            "Renders tilted annular planetary rings with concentric bands and planet shadow casting.",
            "#3F384A", "#8670A8", () => new BiomePlanetaryRingsNode(),
            "rings", "saturn", "orbit", "space", "disc");

        Register<BiomeAuroraNode>("Aurora", "Aurora", CatAtmosphere,
            "Renders animated polar nightside aurora borealis/australis curtain ribbons.",
            "#254642", "#3CC2A0", () => new BiomeAuroraNode(),
            "aurora", "polar", "northern lights", "night", "sky");

        Register<BiomePlanetPhysicsNode>("PlanetPhysics", "Planet Physics", CatAtmosphere,
            "Configures surface gravity, air drag multiplier, and jump height scale per planet or zone.",
            "#38324A", "#7A62B0", () => new BiomePlanetPhysicsNode(),
            "gravity", "physics", "drag", "jump", "low-g", "high-g");

        // ── Utilities ──
        Register<BiomeGraphMergeNode>("GraphMerge", "Graph Merge", CatUtilities,
            "Merges up to 4 inputs (A-D) on Life, Scatter, Climate, Atmosphere, or Height channels.",
            "#3A3548", "#6E5A94", () => new BiomeGraphMergeNode(),
            "merge", "combine", "mux", "join", "multi");
    }

    static void Register<T>(
        string typeName,
        string displayName,
        string category,
        string description,
        string bodyColorHex,
        string headerColorHex,
        Func<BiomeNode> factory,
        params string[] tags) where T : BiomeNode
        => Register<T>(typeName, displayName, category, description, bodyColorHex, headerColorHex, factory, true, tags);

    static void Register<T>(
        string typeName,
        string displayName,
        string category,
        string description,
        string bodyColorHex,
        string headerColorHex,
        Func<BiomeNode> factory,
        bool includeInAddable,
        params string[] tags) where T : BiomeNode
    {
        var desc = new BiomeNodeDescriptor(
            typeName,
            displayName,
            category,
            description,
            bodyColorHex,
            headerColorHex,
            factory,
            tags);
        s_all.Add(desc);
        if (includeInAddable)
            s_addable.Add(desc);
        s_byTypeName[typeName] = desc;
        s_byClrType[typeof(T)] = desc;
    }

    /// <summary>All registered node descriptors including terminal Output.</summary>
    public static IReadOnlyList<BiomeNodeDescriptor> All => s_all;

    /// <summary>All user-addable node descriptors (excludes terminal Output).</summary>
    public static IReadOnlyList<BiomeNodeDescriptor> Addable => s_addable;

    public static BiomeNodeDescriptor? FindByTypeName(string? typeName)
    {
        if (string.IsNullOrEmpty(typeName)) return null;
        return s_byTypeName.TryGetValue(typeName, out var desc) ? desc : null;
    }

    public static BiomeNodeDescriptor? FindByNode(BiomeNode? node)
    {
        if (node == null) return null;
        return s_byClrType.TryGetValue(node.GetType(), out var desc) ? desc : null;
    }

    public static string GetTypeName(BiomeNode node) =>
        FindByNode(node)?.TypeName ?? "Unknown";

    public static BiomeNode? CreateByTypeName(string typeName) =>
        FindByTypeName(typeName)?.Factory();

    /// <summary>Filter addable node descriptors by free-text query across name, type, category, tags, and description.</summary>
    public static IEnumerable<BiomeNodeDescriptor> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return s_addable;

        string[] terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return s_addable.Where(d => MatchesAllTerms(d, terms));
    }

    static bool MatchesAllTerms(BiomeNodeDescriptor d, string[] terms)
    {
        for (int i = 0; i < terms.Length; i++)
        {
            string t = terms[i];
            bool hit =
                d.DisplayName.Contains(t, StringComparison.OrdinalIgnoreCase)
                || d.TypeName.Contains(t, StringComparison.OrdinalIgnoreCase)
                || d.Category.Contains(t, StringComparison.OrdinalIgnoreCase)
                || d.Description.Contains(t, StringComparison.OrdinalIgnoreCase);

            if (!hit)
            {
                for (int k = 0; k < d.SearchTags.Length; k++)
                {
                    if (d.SearchTags[k].Contains(t, StringComparison.OrdinalIgnoreCase))
                    {
                        hit = true;
                        break;
                    }
                }
            }

            if (!hit) return false;
        }
        return true;
    }
}
