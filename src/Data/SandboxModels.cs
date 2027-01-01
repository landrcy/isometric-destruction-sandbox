using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace DestructionSandbox.Data;

public enum FractureArchetype
{
    Splinter,
    Masonry,
    Slab,
    MetalBend,
    GlassShatter
}

public enum QualityTier
{
    Low = 0,
    Medium = 1,
    High = 2,
    Ultra = 3
}

public enum SandboxMode
{
    Build = 0,
    PrebuiltStamp = 1,
    PropPlace = 2,
    Tool = 3
}

public enum ToolKind
{
    Cannon = 0,
    RemoteC4 = 1,
    WreckingBall = 2,
    GodHand = 3,
    WaterTool = 4,
    DropWeight = 5,
    ExplosiveBarrel = 6,
    SpawnFire = 7,
    MetalAnvil = 8,
    Dynamite = 9,
    AntimatterBomb = 10,
    Molotov = 11,
    PlasmaSaw = 12,
    OrbitalIon = 13,
    CryoFreeze = 14,
    GuidedMissile = 15,
    LaserBomb = 16,
    ShockwaveGrenade = 17,
    Nuke = 18,
    Earthquake = 19,
    GravityWell = 20,
    Sledgehammer = 21,
    Interact = 22,
    Rope = 23,
    Balloon = 24,
    Weld = 25,
    Thruster = 26,
    Motor = 27,
    Piston = 28,
    Spring = 29,
    Sculpt = 30
}

public enum SculptBrushMode
{
    Add = 0,
    Carve = 1,
    Paint = 2
}

/// <summary>
/// 100% voxel-built placeable items available inside Place Mode (blocks, structural parts, mini-houses, vehicles, and props).
/// </summary>
public enum PlaceableItemKind
{
    Cube = 0,
    Wall = 1,
    Pillar = 2,
    Beam = 3,
    Slab = 4,
    Ramp = 5,
    MiniHouse = 6,
    Sedan = 7,
    Pickup = 8,
    FuelTanker = 9,
    ExplosiveBarrel = 10,
    SteelAnvil = 11,
    FuelTank = 12
}

public enum VoxelVehicleKind
{
    None = 0,
    Sedan = 1,
    Pickup = 2,
    FuelTanker = 3
}

public enum VehicleCameraMode
{
    SandboxView = 0,
    ThirdPersonFollow = 1
}

public enum WaterMode
{
    FireHose = 0,
    FloodDump = 1
}

public enum StabilityPreviewState
{
    Stable = 0,
    NearLimit = 1,
    WillCollapse = 2,
    Blocked = 3
}

public enum LightingPresetKind
{
    DaylightPhotoStudio = 0,
    GoldenHourCinematic = 1,
    DarkHolodeck = 2
}

public enum CameraLensMode
{
    TelephotoIsometric = 0,
    TrueOrthographic = 1
}

[Flags]
public enum SocketMask : byte
{
    None = 0,
    PosX = 1 << 0,
    NegX = 1 << 1,
    PosY = 1 << 2,
    NegY = 1 << 3,
    PosZ = 1 << 4,
    NegZ = 1 << 5,
    All = PosX | NegX | PosY | NegY | PosZ | NegZ
}

public sealed class MaterialSpec
{
    public string Id { get; set; } = "concrete";
    public string DisplayName { get; set; } = "Concrete";
    public float Density { get; set; } = 2400f;
    public float MassMultiplier { get; set; } = 3.5f;
    public float CompressionLimit { get; set; } = 28.0f;
    public float TensionShearLimit { get; set; } = 12.0f;
    public int MaxCantileverSpan { get; set; } = 2;
    public float BaseHp { get; set; } = 180f;
    public float FractureEnergyThreshold { get; set; } = 55f;
    public float Flammability { get; set; } = 0.0f;
    public float IgnitionHeat { get; set; } = 1.0f;
    public float BurnDurationSec { get; set; } = 20.0f;
    public float CharRate { get; set; } = 0.0f;
    public float SootSusceptibility { get; set; } = 0.65f;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FractureArchetype FractureStyle { get; set; } = FractureArchetype.Slab;
    public string AlbedoHex { get; set; } = "#9AA0A6";
    public float Roughness { get; set; } = 0.84f;
    public float Metallic { get; set; } = 0.04f;
    public float Transmission { get; set; } = 0.0f;
    public float NormalStrength { get; set; } = 0.7f;
    public string AudioBankId { get; set; } = "concrete";

    public MaterialSpec Clone() => (MaterialSpec)MemberwiseClone();
}

public sealed class PieceSpec
{
    public string Id { get; set; } = "wall";
    public string DisplayName { get; set; } = "Wall";
    public float[] SizeMeters { get; set; } = [2.0f, 2.0f, 0.35f];
    public int[] GridFootprint { get; set; } = [1, 1, 1];
    public bool HasGlassPane { get; set; }
    public float MassScale { get; set; } = 1.0f;
    public float SupportBonus { get; set; } = 0.0f;
    public int SpanBonus { get; set; } = 0;
    public bool IsVerticalSupport { get; set; } = true;
    public bool IsHorizontalBeam { get; set; } = false;
    public float BevelWidth { get; set; } = 0.025f;
    public int FractureChunkCount { get; set; } = 8;
    public float[] GrainStretch { get; set; } = [1.0f, 1.0f, 1.0f];
    public string IntactMeshPath { get; set; } = "res://assets/meshes/intact/wall.glb";
    public string[] FractureVariantPaths { get; set; } =
    [
        "res://assets/meshes/fractured/wall_frac_a.glb",
        "res://assets/meshes/fractured/wall_frac_b.glb"
    ];

    public PieceSpec Clone()
    {
        var c = (PieceSpec)MemberwiseClone();
        c.SizeMeters = (float[])SizeMeters.Clone();
        c.GridFootprint = (int[])GridFootprint.Clone();
        c.GrainStretch = (float[])GrainStretch.Clone();
        c.FractureVariantPaths = (string[])FractureVariantPaths.Clone();
        return c;
    }
}

public sealed class PropSpec
{
    public string Id { get; set; } = "explosive_barrel";
    public string DisplayName { get; set; } = "Explosive Barrel";
    public float Mass { get; set; } = 45f;
    public float Radius { get; set; } = 0.38f;
    public float Height { get; set; } = 1.05f;
    public float BaseHp { get; set; } = 35f;
    public float BlastRadius { get; set; } = 6.5f;
    public float BlastImpulse { get; set; } = 420f;
    public float StructuralDamage { get; set; } = 190f;
    public float FireSplashRadius { get; set; } = 5.5f;
    public float CookOffSec { get; set; } = 1.5f;
    public float SkitterSec { get; set; } = 0.0f;
    public float SkitterThrust { get; set; } = 0.0f;
    public float PuddleDurationSec { get; set; } = 0.0f;
    public float PuddleRadius { get; set; } = 0.0f;
    public string AlbedoHex { get; set; } = "#C93B2B";
    public string MeshPath { get; set; } = "res://assets/meshes/intact/explosive_barrel.glb";
}

public sealed class ToolPresetCollection
{
    public string Name { get; set; } = "Default Tactical";
    public CannonConfig Cannon { get; set; } = new();
    public C4Config C4 { get; set; } = new();
    public WreckingBallConfig WreckingBall { get; set; } = new();
    public GodHandConfig GodHand { get; set; } = new();
    public WaterToolConfig Water { get; set; } = new();
    public DropWeightConfig DropWeight { get; set; } = new();
}

public sealed class CannonConfig
{
    public float ProjectileMass { get; set; } = 85f;
    public float MinSpeed { get; set; } = 14f;
    public float MaxSpeed { get; set; } = 52f;
    public float CaliberRadius { get; set; } = 0.34f;
    public float BlastRadius { get; set; } = 4.2f;
    public float BlastImpulse { get; set; } = 340f;
    public float StructuralDamage { get; set; } = 210f;
    public int ClusterCount { get; set; } = 1;
}

public sealed class C4Config
{
    public float BlastRadius { get; set; } = 3.40f;
    public float BlastImpulse { get; set; } = 620f;
    public float StructuralDamage { get; set; } = 700f;
    public float FireSplashRadius { get; set; } = 1.30f;
    public float SequentialDelaySec { get; set; } = 0.08f;
    public bool SequentialDetonation { get; set; } = false;
}

public sealed class WreckingBallConfig
{
    public float BallMass { get; set; } = 650f;
    public float BallRadius { get; set; } = 1.05f;
    public float CableLength { get; set; } = 11.0f;
    public float AnchorHeight { get; set; } = 16.0f;
    public float SwingGain { get; set; } = 26.0f;
    public float ImpactDamageScale { get; set; } = 1.45f;
}

public sealed class GodHandConfig
{
    public float MaxPullForce { get; set; } = 280f;
    public float RipChargeRate { get; set; } = 1.15f;
    public float ThrowVelocityScale { get; set; } = 1.35f;
    public float SpringStiffness { get; set; } = 65f;
    public float SpringDamping { get; set; } = 9.5f;
}

public sealed class WaterToolConfig
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public WaterMode Mode { get; set; } = WaterMode.FireHose;
    public float HosePressure { get; set; } = 26.0f;
    public int HoseParticlesPerSec { get; set; } = 2400;
    public int FloodBurstCount { get; set; } = 8500;
    public float Viscosity { get; set; } = 0.08f;
    public float SurfaceTension { get; set; } = 0.015f;
    public float ExtinguishRate { get; set; } = 2.2f;
    public float SteamRate { get; set; } = 1.6f;
    public float GlassShatterImpulse { get; set; } = 18.0f;
    public float DebrisPushForce { get; set; } = 42.0f;
}

public sealed class DropWeightConfig
{
    public float Mass { get; set; } = 1400f;
    public float DropHeight { get; set; } = 22f;
    public float WidthMeters { get; set; } = 2.4f;
    public float ImpactDamageScale { get; set; } = 1.6f;
}

public sealed class ElementalConfig
{
    public string Name { get; set; } = "Houdini Studio Daylight";
    public float WindDirectionDeg { get; set; } = 32f;
    public float WindSpeed { get; set; } = 5.5f;
    public float WindGustAmplitude { get; set; } = 2.0f;
    public float WindGustFreq { get; set; } = 0.35f;
    public float FireBurnSpeedScale { get; set; } = 1.0f;
    public float HeatSpreadRadius { get; set; } = 2.8f;
    public float WindHeatSkew { get; set; } = 0.45f;
    public float CurlNoiseTurbulence { get; set; } = 1.25f;
    public float SmokeDensity { get; set; } = 0.85f;
    public float SteamDensity { get; set; } = 0.90f;
    public float WaterViscosityScale { get; set; } = 1.0f;
    public float WaterSurfaceTensionScale { get; set; } = 1.0f;
    public float SunAzimuthDeg { get; set; } = 38f;
    public float SunElevationDeg { get; set; } = 46f;
    public float StudioExposure { get; set; } = 1.05f;
    public float AmbientEnergy { get; set; } = 0.42f;
    public int BaseplateSizeMeters { get; set; } = 64;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LightingPresetKind LightingPreset { get; set; } = LightingPresetKind.DaylightPhotoStudio;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CameraLensMode LensMode { get; set; } = CameraLensMode.TelephotoIsometric;
}

public sealed class QualityPreset
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public QualityTier Tier { get; set; } = QualityTier.High;
    public int MaxWaterParticles { get; set; } = 30000;
    public int WaterSolverIterations { get; set; } = 3;
    public int WaterBlurPasses { get; set; } = 3;
    public bool WaterRefraction { get; set; } = true;
    public bool WaterFoam { get; set; } = true;
    public bool WaterCaustics { get; set; } = false;
    public int MaxActiveShards { get; set; } = 500;
    public int MaxStaticRubble { get; set; } = 1000;
    public int MaxFireSmokeParticles { get; set; } = 14000;
    public int MaxDynamicFireLights { get; set; } = 4;
    public int ShadowCastingFireLights { get; set; } = 0;
    public int ShadowMapSize { get; set; } = 4096;
    public int ShadowCascades { get; set; } = 4;
    public bool EnableSsao { get; set; } = true;
    public bool EnableSsil { get; set; } = false;
    public bool EnableTaa { get; set; } = true;
    public bool EnableGlow { get; set; } = true;
}

public sealed class BlueprintPieceEntry
{
    public int[] Pos { get; set; } = [0, 0, 0];
    public int RotY { get; set; } = 0;
    public string Piece { get; set; } = "wall";
    public string Mat { get; set; } = "concrete";
}

public sealed class BlueprintPropEntry
{
    public float[] Pos { get; set; } = [0f, 0f, 0f];
    public float RotDeg { get; set; } = 0f;
    public string Prop { get; set; } = "explosive_barrel";
}

public sealed class BlueprintDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string Name { get; set; } = "untitled";
    public string Type { get; set; } = "blueprint"; // "blueprint" | "arena"
    public float GridSizeMeters { get; set; } = 2.0f;
    public int[] Bounds { get; set; } = [1, 1, 1];
    public List<BlueprintPieceEntry> Pieces { get; set; } = new();
    public List<BlueprintPropEntry> Props { get; set; } = new();
}
