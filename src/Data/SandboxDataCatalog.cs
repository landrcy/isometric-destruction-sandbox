using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DestructionSandbox.Data;

/// <summary>
/// Pure-C# data registry shared by the Godot runtime, Godot C# Editor plugins,
/// live F1 Customizer Drawer, and headless unit/benchmark test suite.
/// </summary>
public sealed class SandboxDataCatalog
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter() }
    };

    public Dictionary<string, MaterialSpec> Materials { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PieceSpec> Pieces { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PropSpec> Props { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<QualityTier, QualityPreset> QualityPresets { get; } = new();
    public ToolPresetCollection Tools { get; set; } = new();
    public ElementalConfig Atmosphere { get; set; } = new();

    public static SandboxDataCatalog CreateDefaults()
    {
        var cat = new SandboxDataCatalog();

        cat.Materials["wood"] = new MaterialSpec
        {
            Id = "wood",
            DisplayName = "Timber Wood",
            Density = 650f,
            MassMultiplier = 1.0f,
            CompressionLimit = 6.0f,
            TensionShearLimit = 7.5f,
            MaxCantileverSpan = 2,
            BaseHp = 75f,
            FractureEnergyThreshold = 26f,
            Flammability = 0.92f,
            IgnitionHeat = 0.55f,
            BurnDurationSec = 19.0f,
            CharRate = 0.065f,
            SootSusceptibility = 0.95f,
            FractureStyle = FractureArchetype.Splinter,
            AlbedoHex = "#8C6D50",
            Roughness = 0.80f,
            Metallic = 0.0f,
            Transmission = 0.0f,
            NormalStrength = 0.72f,
            AudioBankId = "wood"
        };

        cat.Materials["brick"] = new MaterialSpec
        {
            Id = "brick",
            DisplayName = "Masonry Brick",
            Density = 1900f,
            MassMultiplier = 2.5f,
            CompressionLimit = 14.0f,
            TensionShearLimit = 4.5f,
            MaxCantileverSpan = 1,
            BaseHp = 120f,
            FractureEnergyThreshold = 34f,
            Flammability = 0.0f,
            IgnitionHeat = 99f,
            BurnDurationSec = 0f,
            CharRate = 0.0f,
            SootSusceptibility = 0.75f,
            FractureStyle = FractureArchetype.Masonry,
            AlbedoHex = "#86473B",
            Roughness = 0.90f,
            Metallic = 0.0f,
            Transmission = 0.0f,
            NormalStrength = 0.92f,
            AudioBankId = "brick"
        };

        cat.Materials["concrete"] = new MaterialSpec
        {
            Id = "concrete",
            DisplayName = "Cast Concrete",
            Density = 2400f,
            MassMultiplier = 3.5f,
            CompressionLimit = 28.0f,
            TensionShearLimit = 10.5f,
            MaxCantileverSpan = 2,
            BaseHp = 195f,
            FractureEnergyThreshold = 62f,
            Flammability = 0.0f,
            IgnitionHeat = 99f,
            BurnDurationSec = 0f,
            CharRate = 0.0f,
            SootSusceptibility = 0.68f,
            FractureStyle = FractureArchetype.Slab,
            AlbedoHex = "#95989C",
            Roughness = 0.86f,
            Metallic = 0.02f,
            Transmission = 0.0f,
            NormalStrength = 0.82f,
            AudioBankId = "concrete"
        };

        cat.Materials["steel"] = new MaterialSpec
        {
            Id = "steel",
            DisplayName = "Structural Steel",
            Density = 7850f,
            MassMultiplier = 2.8f,
            CompressionLimit = 40.0f,
            TensionShearLimit = 36.0f,
            MaxCantileverSpan = 4,
            BaseHp = 290f,
            FractureEnergyThreshold = 135f,
            Flammability = 0.0f,
            IgnitionHeat = 99f,
            BurnDurationSec = 0f,
            CharRate = 0.0f,
            SootSusceptibility = 0.40f,
            FractureStyle = FractureArchetype.MetalBend,
            AlbedoHex = "#343B44",
            Roughness = 0.36f,
            Metallic = 0.86f,
            Transmission = 0.0f,
            NormalStrength = 0.45f,
            AudioBankId = "steel"
        };

        cat.Materials["glass"] = new MaterialSpec
        {
            Id = "glass",
            DisplayName = "Architectural Glass",
            Density = 2500f,
            MassMultiplier = 0.4f,
            CompressionLimit = 2.2f,
            TensionShearLimit = 1.8f,
            MaxCantileverSpan = 1,
            BaseHp = 16f,
            FractureEnergyThreshold = 7.5f,
            Flammability = 0.0f,
            IgnitionHeat = 99f,
            BurnDurationSec = 0f,
            CharRate = 0.0f,
            SootSusceptibility = 0.30f,
            FractureStyle = FractureArchetype.GlassShatter,
            AlbedoHex = "#98C6D6",
            Roughness = 0.06f,
            Metallic = 0.08f,
            Transmission = 0.78f,
            NormalStrength = 0.1f,
            AudioBankId = "glass"
        };

        // 13 Architectural 2m Pieces (8 core + 5 cinema architectural hero pieces)
        cat.Pieces["wall"] = new PieceSpec
        {
            Id = "wall", DisplayName = "Wall",
            SizeMeters = [2.0f, 2.0f, 0.28f], MassScale = 1.0f,
            IsVerticalSupport = true, IsHorizontalBeam = false,
            BevelWidth = 0.016f, FractureChunkCount = 10,
            IntactMeshPath = "res://assets/meshes/intact/wall.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/wall_frac_a.glb", "res://assets/meshes/fractured/wall_frac_b.glb"]
        };
        cat.Pieces["window_wall"] = new PieceSpec
        {
            Id = "window_wall", DisplayName = "Window Wall",
            SizeMeters = [2.0f, 2.0f, 0.28f], HasGlassPane = true, MassScale = 0.78f,
            IsVerticalSupport = true, IsHorizontalBeam = false,
            BevelWidth = 0.016f, FractureChunkCount = 9,
            IntactMeshPath = "res://assets/meshes/intact/window_wall.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/window_wall_frac_a.glb", "res://assets/meshes/fractured/window_wall_frac_b.glb"]
        };
        cat.Pieces["curtain_wall"] = new PieceSpec
        {
            Id = "curtain_wall", DisplayName = "Curtain Wall",
            SizeMeters = [2.0f, 2.0f, 0.22f], HasGlassPane = true, MassScale = 0.62f,
            IsVerticalSupport = true, IsHorizontalBeam = false,
            BevelWidth = 0.012f, FractureChunkCount = 8,
            IntactMeshPath = "res://assets/meshes/intact/curtain_wall.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/curtain_wall_frac_a.glb", "res://assets/meshes/fractured/curtain_wall_frac_b.glb"]
        };
        cat.Pieces["door_wall"] = new PieceSpec
        {
            Id = "door_wall", DisplayName = "Door / Bay Wall",
            SizeMeters = [2.0f, 2.0f, 0.28f], HasGlassPane = false, MassScale = 0.80f,
            IsVerticalSupport = true, IsHorizontalBeam = false,
            BevelWidth = 0.016f, FractureChunkCount = 9,
            IntactMeshPath = "res://assets/meshes/intact/door_wall.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/door_wall_frac_a.glb", "res://assets/meshes/fractured/door_wall_frac_b.glb"]
        };
        cat.Pieces["pillar"] = new PieceSpec
        {
            Id = "pillar", DisplayName = "Pillar",
            SizeMeters = [0.38f, 2.0f, 0.38f], MassScale = 0.62f, SupportBonus = 0.28f,
            IsVerticalSupport = true, IsHorizontalBeam = false,
            BevelWidth = 0.014f, FractureChunkCount = 7, GrainStretch = [0.6f, 2.3f, 0.6f],
            IntactMeshPath = "res://assets/meshes/intact/pillar.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/pillar_frac_a.glb", "res://assets/meshes/fractured/pillar_frac_b.glb"]
        };
        cat.Pieces["floor_slab"] = new PieceSpec
        {
            Id = "floor_slab", DisplayName = "Floor Slab",
            SizeMeters = [2.02f, 0.26f, 2.02f], MassScale = 1.10f,
            IsVerticalSupport = false, IsHorizontalBeam = true,
            BevelWidth = 0.014f, FractureChunkCount = 11,
            IntactMeshPath = "res://assets/meshes/intact/floor_slab.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/floor_slab_frac_a.glb", "res://assets/meshes/fractured/floor_slab_frac_b.glb"]
        };
        cat.Pieces["road_deck"] = new PieceSpec
        {
            Id = "road_deck", DisplayName = "Road Deck",
            SizeMeters = [2.02f, 0.34f, 2.04f], MassScale = 1.15f, SpanBonus = 1,
            IsVerticalSupport = false, IsHorizontalBeam = true,
            BevelWidth = 0.014f, FractureChunkCount = 10,
            IntactMeshPath = "res://assets/meshes/intact/road_deck.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/road_deck_frac_a.glb", "res://assets/meshes/fractured/road_deck_frac_b.glb"]
        };
        cat.Pieces["beam"] = new PieceSpec
        {
            Id = "beam", DisplayName = "Beam / Girder",
            SizeMeters = [2.0f, 0.34f, 0.32f], MassScale = 0.58f, SpanBonus = 1,
            IsVerticalSupport = false, IsHorizontalBeam = true,
            BevelWidth = 0.012f, FractureChunkCount = 7, GrainStretch = [2.4f, 0.6f, 0.6f],
            IntactMeshPath = "res://assets/meshes/intact/beam.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/beam_frac_a.glb", "res://assets/meshes/fractured/beam_frac_b.glb"]
        };
        cat.Pieces["sloped_roof"] = new PieceSpec
        {
            Id = "sloped_roof", DisplayName = "Sloped Roof",
            SizeMeters = [2.04f, 1.35f, 2.16f], MassScale = 0.72f,
            IsVerticalSupport = false, IsHorizontalBeam = true,
            BevelWidth = 0.014f, FractureChunkCount = 9,
            IntactMeshPath = "res://assets/meshes/intact/sloped_roof.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/sloped_roof_frac_a.glb", "res://assets/meshes/fractured/sloped_roof_frac_b.glb"]
        };
        cat.Pieces["stairs"] = new PieceSpec
        {
            Id = "stairs", DisplayName = "Stairs / Ramp",
            SizeMeters = [2.0f, 2.0f, 2.0f], MassScale = 0.90f,
            IsVerticalSupport = true, IsHorizontalBeam = true,
            BevelWidth = 0.012f, FractureChunkCount = 9,
            IntactMeshPath = "res://assets/meshes/intact/stairs.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/stairs_frac_a.glb", "res://assets/meshes/fractured/stairs_frac_b.glb"]
        };
        cat.Pieces["support_brace"] = new PieceSpec
        {
            Id = "support_brace", DisplayName = "Support Brace",
            SizeMeters = [2.0f, 2.0f, 0.28f], MassScale = 0.52f, SupportBonus = 0.38f, SpanBonus = 1,
            IsVerticalSupport = true, IsHorizontalBeam = true,
            BevelWidth = 0.012f, FractureChunkCount = 7,
            IntactMeshPath = "res://assets/meshes/intact/support_brace.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/support_brace_frac_a.glb", "res://assets/meshes/fractured/support_brace_frac_b.glb"]
        };
        cat.Pieces["truss_span"] = new PieceSpec
        {
            Id = "truss_span", DisplayName = "Lattice Truss",
            SizeMeters = [2.0f, 2.0f, 0.34f], MassScale = 0.55f, SupportBonus = 0.42f, SpanBonus = 2,
            IsVerticalSupport = true, IsHorizontalBeam = true,
            BevelWidth = 0.010f, FractureChunkCount = 8,
            IntactMeshPath = "res://assets/meshes/intact/truss_span.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/truss_span_frac_a.glb", "res://assets/meshes/fractured/truss_span_frac_b.glb"]
        };
        cat.Pieces["rooftop_hvac"] = new PieceSpec
        {
            Id = "rooftop_hvac", DisplayName = "Rooftop HVAC",
            SizeMeters = [1.85f, 1.35f, 1.85f], MassScale = 0.48f,
            IsVerticalSupport = false, IsHorizontalBeam = false,
            BevelWidth = 0.012f, FractureChunkCount = 7,
            IntactMeshPath = "res://assets/meshes/intact/rooftop_hvac.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/rooftop_hvac_frac_a.glb", "res://assets/meshes/fractured/rooftop_hvac_frac_b.glb"]
        };

        // 3 Interactive Props
        cat.Props["explosive_barrel"] = new PropSpec
        {
            Id = "explosive_barrel", DisplayName = "Explosive Barrel",
            Mass = 48f, Radius = 0.38f, Height = 1.05f, BaseHp = 32f,
            BlastRadius = 6.8f, BlastImpulse = 460f, StructuralDamage = 210f,
            FireSplashRadius = 5.2f, CookOffSec = 1.5f,
            AlbedoHex = "#C9392C",
            MeshPath = "res://assets/meshes/intact/explosive_barrel.glb"
        };
        cat.Props["fuel_tank"] = new PropSpec
        {
            Id = "fuel_tank", DisplayName = "Pressurized Fuel Tank",
            Mass = 125f, Radius = 0.56f, Height = 1.85f, BaseHp = 50f,
            BlastRadius = 10.5f, BlastImpulse = 860f, StructuralDamage = 390f,
            FireSplashRadius = 8.5f, CookOffSec = 1.85f,
            SkitterSec = 1.45f, SkitterThrust = 2400f,
            PuddleDurationSec = 16.0f, PuddleRadius = 4.6f,
            AlbedoHex = "#D97B1E",
            MeshPath = "res://assets/meshes/intact/fuel_tank.glb"
        };
        cat.Props["drop_weight"] = new PropSpec
        {
            Id = "drop_weight", DisplayName = "Heavy Drop-Weight",
            Mass = 1400f, Radius = 1.1f, Height = 1.35f, BaseHp = 9999f,
            BlastRadius = 0f, BlastImpulse = 0f, StructuralDamage = 0f,
            AlbedoHex = "#2E343B",
            MeshPath = "res://assets/meshes/intact/drop_weight.glb"
        };

        // 4 Graphics & Simulation Quality Tiers (Fast 60+ FPS defaults; baked voxel AO replaces heavy SSAO on Low/Med/High)
        cat.QualityPresets[QualityTier.Low] = new QualityPreset
        {
            Tier = QualityTier.Low,
            MaxWaterParticles = 5000, WaterSolverIterations = 2, WaterBlurPasses = 1,
            WaterRefraction = false, WaterFoam = false, WaterCaustics = false,
            MaxActiveShards = 140, MaxStaticRubble = 300,
            MaxFireSmokeParticles = 1200, MaxDynamicFireLights = 0, ShadowCastingFireLights = 0,
            ShadowMapSize = 1024, ShadowCascades = 2,
            EnableSsao = false, EnableSsil = false, EnableTaa = false, EnableGlow = false
        };
        cat.QualityPresets[QualityTier.Medium] = new QualityPreset
        {
            Tier = QualityTier.Medium,
            MaxWaterParticles = 9000, WaterSolverIterations = 2, WaterBlurPasses = 2,
            WaterRefraction = true, WaterFoam = false, WaterCaustics = false,
            MaxActiveShards = 220, MaxStaticRubble = 500,
            MaxFireSmokeParticles = 3000, MaxDynamicFireLights = 1, ShadowCastingFireLights = 0,
            ShadowMapSize = 1536, ShadowCascades = 2,
            EnableSsao = false, EnableSsil = false, EnableTaa = false, EnableGlow = true
        };
        cat.QualityPresets[QualityTier.High] = new QualityPreset
        {
            Tier = QualityTier.High,
            MaxWaterParticles = 14000, WaterSolverIterations = 2, WaterBlurPasses = 3,
            WaterRefraction = true, WaterFoam = true, WaterCaustics = false,
            MaxActiveShards = 300, MaxStaticRubble = 750,
            MaxFireSmokeParticles = 6000, MaxDynamicFireLights = 2, ShadowCastingFireLights = 0,
            ShadowMapSize = 2048, ShadowCascades = 2,
            EnableSsao = false, EnableSsil = false, EnableTaa = false, EnableGlow = true
        };
        cat.QualityPresets[QualityTier.Ultra] = new QualityPreset
        {
            Tier = QualityTier.Ultra,
            MaxWaterParticles = 30000, WaterSolverIterations = 3, WaterBlurPasses = 4,
            WaterRefraction = true, WaterFoam = true, WaterCaustics = true,
            MaxActiveShards = 550, MaxStaticRubble = 1200,
            MaxFireSmokeParticles = 16000, MaxDynamicFireLights = 6, ShadowCastingFireLights = 1,
            ShadowMapSize = 4096, ShadowCascades = 4,
            EnableSsao = true, EnableSsil = false, EnableTaa = true, EnableGlow = true
        };

        return cat;
    }

    public MaterialSpec GetMaterial(string id) =>
        Materials.TryGetValue(id, out var m) ? m : Materials["concrete"];

    public PieceSpec GetPiece(string id) =>
        Pieces.TryGetValue(id, out var p) ? p : Pieces["wall"];

    public PropSpec GetProp(string id) =>
        Props.TryGetValue(id, out var p) ? p : Props["explosive_barrel"];

    public void SaveToDirectory(string rootDir)
    {
        Directory.CreateDirectory(Path.Combine(rootDir, "materials"));
        Directory.CreateDirectory(Path.Combine(rootDir, "pieces"));
        Directory.CreateDirectory(Path.Combine(rootDir, "tools"));
        Directory.CreateDirectory(Path.Combine(rootDir, "elemental"));

        foreach (var kv in Materials)
            File.WriteAllText(Path.Combine(rootDir, "materials", $"{kv.Key}.json"), JsonSerializer.Serialize(kv.Value, JsonOptions));
        File.WriteAllText(Path.Combine(rootDir, "pieces", "catalog.json"), JsonSerializer.Serialize(Pieces.Values, JsonOptions));
        File.WriteAllText(Path.Combine(rootDir, "pieces", "props.json"), JsonSerializer.Serialize(Props.Values, JsonOptions));
        File.WriteAllText(Path.Combine(rootDir, "tools", "default_tools.json"), JsonSerializer.Serialize(Tools, JsonOptions));
        File.WriteAllText(Path.Combine(rootDir, "elemental", "default_atmosphere.json"), JsonSerializer.Serialize(Atmosphere, JsonOptions));
        File.WriteAllText(Path.Combine(rootDir, "quality_presets.json"), JsonSerializer.Serialize(QualityPresets.Values, JsonOptions));
    }

    public void LoadOverridesFromDirectory(string rootDir)
    {
        if (!Directory.Exists(rootDir)) return;

        var matDir = Path.Combine(rootDir, "materials");
        if (Directory.Exists(matDir))
        {
            foreach (var file in Directory.EnumerateFiles(matDir, "*.json"))
            {
                var mat = JsonSerializer.Deserialize<MaterialSpec>(File.ReadAllText(file), JsonOptions);
                if (mat != null && !string.IsNullOrWhiteSpace(mat.Id))
                    Materials[mat.Id] = mat;
            }
        }

        var pieceFile = Path.Combine(rootDir, "pieces", "catalog.json");
        if (File.Exists(pieceFile))
        {
            var list = JsonSerializer.Deserialize<List<PieceSpec>>(File.ReadAllText(pieceFile), JsonOptions);
            if (list != null)
                foreach (var p in list) if (!string.IsNullOrWhiteSpace(p.Id)) Pieces[p.Id] = p;
        }

        var propFile = Path.Combine(rootDir, "pieces", "props.json");
        if (File.Exists(propFile))
        {
            var list = JsonSerializer.Deserialize<List<PropSpec>>(File.ReadAllText(propFile), JsonOptions);
            if (list != null)
                foreach (var p in list) if (!string.IsNullOrWhiteSpace(p.Id)) Props[p.Id] = p;
        }

        var toolFile = Path.Combine(rootDir, "tools", "default_tools.json");
        if (File.Exists(toolFile))
        {
            var t = JsonSerializer.Deserialize<ToolPresetCollection>(File.ReadAllText(toolFile), JsonOptions);
            if (t != null) Tools = t;
        }

        var atmFile = Path.Combine(rootDir, "elemental", "default_atmosphere.json");
        if (File.Exists(atmFile))
        {
            var a = JsonSerializer.Deserialize<ElementalConfig>(File.ReadAllText(atmFile), JsonOptions);
            if (a != null) Atmosphere = a;
        }

        var qFile = Path.Combine(rootDir, "quality_presets.json");
        if (File.Exists(qFile))
        {
            var list = JsonSerializer.Deserialize<List<QualityPreset>>(File.ReadAllText(qFile), JsonOptions);
            if (list != null)
                foreach (var q in list) QualityPresets[q.Tier] = q;
        }
    }
}
