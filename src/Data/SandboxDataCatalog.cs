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
            AlbedoHex = "#B78A5B",
            Roughness = 0.78f,
            Metallic = 0.0f,
            Transmission = 0.0f,
            NormalStrength = 0.65f,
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
            AlbedoHex = "#A95541",
            Roughness = 0.88f,
            Metallic = 0.0f,
            Transmission = 0.0f,
            NormalStrength = 0.85f,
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
            AlbedoHex = "#9EA4AA",
            Roughness = 0.84f,
            Metallic = 0.03f,
            Transmission = 0.0f,
            NormalStrength = 0.72f,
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
            AlbedoHex = "#48525E",
            Roughness = 0.34f,
            Metallic = 0.86f,
            Transmission = 0.0f,
            NormalStrength = 0.40f,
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
            AlbedoHex = "#BFE5EE",
            Roughness = 0.08f,
            Metallic = 0.05f,
            Transmission = 0.76f,
            NormalStrength = 0.1f,
            AudioBankId = "glass"
        };

        // 8 Architectural 2m Pieces
        cat.Pieces["wall"] = new PieceSpec
        {
            Id = "wall", DisplayName = "Wall",
            SizeMeters = [2.0f, 2.0f, 0.35f], MassScale = 1.0f,
            IsVerticalSupport = true, IsHorizontalBeam = false,
            BevelWidth = 0.022f, FractureChunkCount = 9,
            IntactMeshPath = "res://assets/meshes/intact/wall.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/wall_frac_a.glb", "res://assets/meshes/fractured/wall_frac_b.glb"]
        };
        cat.Pieces["window_wall"] = new PieceSpec
        {
            Id = "window_wall", DisplayName = "Window Wall",
            SizeMeters = [2.0f, 2.0f, 0.35f], HasGlassPane = true, MassScale = 0.78f,
            IsVerticalSupport = true, IsHorizontalBeam = false,
            BevelWidth = 0.022f, FractureChunkCount = 8,
            IntactMeshPath = "res://assets/meshes/intact/window_wall.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/window_wall_frac_a.glb", "res://assets/meshes/fractured/window_wall_frac_b.glb"]
        };
        cat.Pieces["pillar"] = new PieceSpec
        {
            Id = "pillar", DisplayName = "Pillar",
            SizeMeters = [0.55f, 2.0f, 0.55f], MassScale = 0.65f, SupportBonus = 0.25f,
            IsVerticalSupport = true, IsHorizontalBeam = false,
            BevelWidth = 0.02f, FractureChunkCount = 6, GrainStretch = [0.6f, 2.2f, 0.6f],
            IntactMeshPath = "res://assets/meshes/intact/pillar.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/pillar_frac_a.glb", "res://assets/meshes/fractured/pillar_frac_b.glb"]
        };
        cat.Pieces["floor_slab"] = new PieceSpec
        {
            Id = "floor_slab", DisplayName = "Floor Slab",
            SizeMeters = [2.0f, 0.32f, 2.0f], MassScale = 1.15f,
            IsVerticalSupport = false, IsHorizontalBeam = true,
            BevelWidth = 0.02f, FractureChunkCount = 10,
            IntactMeshPath = "res://assets/meshes/intact/floor_slab.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/floor_slab_frac_a.glb", "res://assets/meshes/fractured/floor_slab_frac_b.glb"]
        };
        cat.Pieces["beam"] = new PieceSpec
        {
            Id = "beam", DisplayName = "Beam / Girder",
            SizeMeters = [2.0f, 0.42f, 0.42f], MassScale = 0.62f, SpanBonus = 1,
            IsVerticalSupport = false, IsHorizontalBeam = true,
            BevelWidth = 0.018f, FractureChunkCount = 6, GrainStretch = [2.4f, 0.6f, 0.6f],
            IntactMeshPath = "res://assets/meshes/intact/beam.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/beam_frac_a.glb", "res://assets/meshes/fractured/beam_frac_b.glb"]
        };
        cat.Pieces["sloped_roof"] = new PieceSpec
        {
            Id = "sloped_roof", DisplayName = "Sloped Roof",
            SizeMeters = [2.0f, 2.0f, 2.0f], MassScale = 0.85f,
            IsVerticalSupport = false, IsHorizontalBeam = true,
            BevelWidth = 0.022f, FractureChunkCount = 8,
            IntactMeshPath = "res://assets/meshes/intact/sloped_roof.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/sloped_roof_frac_a.glb", "res://assets/meshes/fractured/sloped_roof_frac_b.glb"]
        };
        cat.Pieces["stairs"] = new PieceSpec
        {
            Id = "stairs", DisplayName = "Stairs / Ramp",
            SizeMeters = [2.0f, 2.0f, 2.0f], MassScale = 0.95f,
            IsVerticalSupport = true, IsHorizontalBeam = true,
            BevelWidth = 0.016f, FractureChunkCount = 8,
            IntactMeshPath = "res://assets/meshes/intact/stairs.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/stairs_frac_a.glb", "res://assets/meshes/fractured/stairs_frac_b.glb"]
        };
        cat.Pieces["support_brace"] = new PieceSpec
        {
            Id = "support_brace", DisplayName = "Support Brace",
            SizeMeters = [2.0f, 2.0f, 0.36f], MassScale = 0.55f, SupportBonus = 0.35f, SpanBonus = 1,
            IsVerticalSupport = true, IsHorizontalBeam = true,
            BevelWidth = 0.018f, FractureChunkCount = 6,
            IntactMeshPath = "res://assets/meshes/intact/support_brace.glb",
            FractureVariantPaths = ["res://assets/meshes/fractured/support_brace_frac_a.glb", "res://assets/meshes/fractured/support_brace_frac_b.glb"]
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

        // 4 Graphics & Simulation Quality Tiers (Hard floor >= 30 FPS on good PC)
        cat.QualityPresets[QualityTier.Low] = new QualityPreset
        {
            Tier = QualityTier.Low,
            MaxWaterParticles = 5000, WaterSolverIterations = 2, WaterBlurPasses = 1,
            WaterRefraction = false, WaterFoam = false, WaterCaustics = false,
            MaxActiveShards = 200, MaxStaticRubble = 400,
            MaxFireSmokeParticles = 2000, MaxDynamicFireLights = 0, ShadowCastingFireLights = 0,
            ShadowMapSize = 1024, ShadowCascades = 2,
            EnableSsao = false, EnableSsil = false, EnableTaa = false, EnableGlow = true
        };
        cat.QualityPresets[QualityTier.Medium] = new QualityPreset
        {
            Tier = QualityTier.Medium,
            MaxWaterParticles = 15000, WaterSolverIterations = 2, WaterBlurPasses = 2,
            WaterRefraction = true, WaterFoam = false, WaterCaustics = false,
            MaxActiveShards = 350, MaxStaticRubble = 700,
            MaxFireSmokeParticles = 6000, MaxDynamicFireLights = 2, ShadowCastingFireLights = 0,
            ShadowMapSize = 2048, ShadowCascades = 3,
            EnableSsao = true, EnableSsil = false, EnableTaa = false, EnableGlow = true
        };
        cat.QualityPresets[QualityTier.High] = new QualityPreset
        {
            Tier = QualityTier.High,
            MaxWaterParticles = 30000, WaterSolverIterations = 3, WaterBlurPasses = 3,
            WaterRefraction = true, WaterFoam = true, WaterCaustics = false,
            MaxActiveShards = 500, MaxStaticRubble = 1000,
            MaxFireSmokeParticles = 14000, MaxDynamicFireLights = 4, ShadowCastingFireLights = 0,
            ShadowMapSize = 4096, ShadowCascades = 4,
            EnableSsao = true, EnableSsil = false, EnableTaa = true, EnableGlow = true
        };
        cat.QualityPresets[QualityTier.Ultra] = new QualityPreset
        {
            Tier = QualityTier.Ultra,
            MaxWaterParticles = 60000, WaterSolverIterations = 4, WaterBlurPasses = 4,
            WaterRefraction = true, WaterFoam = true, WaterCaustics = true,
            MaxActiveShards = 800, MaxStaticRubble = 1500,
            MaxFireSmokeParticles = 30000, MaxDynamicFireLights = 8, ShadowCastingFireLights = 2,
            ShadowMapSize = 4096, ShadowCascades = 4,
            EnableSsao = true, EnableSsil = true, EnableTaa = true, EnableGlow = true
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
