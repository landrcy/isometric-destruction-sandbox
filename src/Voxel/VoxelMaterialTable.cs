using System;
using System.Numerics;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Authoritative physical &amp; visual properties for every VoxelMaterial.
/// Drives material durability, real density (kg/m^3), mortar-seam vs. mid-brick fracture thresholds,
/// structural load-bearing pressure capacity, voxel-by-voxel flammability, and Teardown-style PBR shading.
/// </summary>
public readonly record struct VoxelMaterialProps(
    VoxelMaterial Material,
    string LegacyMaterialId,
    string DisplayName,
    float DensityKgPerM3,
    float DurabilityHp,           // Effective voxel durability scale (glass=18 .. steel=780)
    float MortarSeamThresholdKpa, // Pressure where mortar/joint seams fail & whole bricks/planks pop free
    float InternalFractureKpa,    // Pressure where the brick/plank/slab itself fractures through its body!
    float CompressionLimitKpa,    // Max vertical weight pressure before crushing under static load
    float CantileverSpanMeters,   // Max unsupported horizontal overhang before bending failure
    float Flammability,           // 0 = fireproof, 0..1 = burnability
    float BurnTimeSec,            // Seconds for a burning voxel to char & turn to ash
    float ThermalConductivity,    // How fast heat spreads to neighboring voxels
    Vector3 BaseColorRgb,         // Linear-friendly base sRGB color (0..1)
    Vector3 AltColorRgb,          // Secondary shade for ColorVar per-brick/plank richness
    float Roughness,
    float Metallic,
    bool HasMortarUnitSeams,      // True for Brick/Stone: moderate force prefers UnitId mortar boundaries!
    bool HasGrainUnitSeams,       // True for WoodPlank/WoodBeam: splits along grain UnitIds
    string AudioBankId
)
{
    public float VoxelMassKg => DensityKgPerM3 * VoxelConstants.VoxelVolumeM3;
}

public static class VoxelMaterialTable
{
    private static readonly VoxelMaterialProps[] Table = new VoxelMaterialProps[32];

    static VoxelMaterialTable()
    {
        Register(new VoxelMaterialProps(
            VoxelMaterial.Air, "concrete", "Air",
            DensityKgPerM3: 0f, DurabilityHp: 0f,
            MortarSeamThresholdKpa: 0f, InternalFractureKpa: 0f,
            CompressionLimitKpa: 0f, CantileverSpanMeters: 0f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0f,
            BaseColorRgb: Vector3.Zero, AltColorRgb: Vector3.Zero,
            Roughness: 1f, Metallic: 0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "concrete"));

        // BRICK: Classic kiln-fired terracotta masonry.
        // Low mortar bond (58 kPa) vs strong fired clay body (215 kPa) ->
        // medium blasts & glancing impacts pop WHOLE BRICKS along mortar seams;
        // heavy blasts & direct anvil impacts shatter RIGHT THROUGH bricks into jagged chips!
        Register(new VoxelMaterialProps(
            VoxelMaterial.Brick, "brick", "Brick",
            DensityKgPerM3: 1920f, DurabilityHp: 165f,
            MortarSeamThresholdKpa: 58f, InternalFractureKpa: 215f,
            CompressionLimitKpa: 520f, CantileverSpanMeters: 1.35f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.20f,
            BaseColorRgb: new Vector3(0.66f, 0.27f, 0.17f),
            AltColorRgb: new Vector3(0.47f, 0.19f, 0.13f),
            Roughness: 0.86f, Metallic: 0.02f,
            HasMortarUnitSeams: true, HasGrainUnitSeams: false, AudioBankId: "brick"));

        Register(new VoxelMaterialProps(
            VoxelMaterial.Mortar, "brick", "Mortar",
            DensityKgPerM3: 1680f, DurabilityHp: 62f,
            MortarSeamThresholdKpa: 38f, InternalFractureKpa: 75f,
            CompressionLimitKpa: 290f, CantileverSpanMeters: 0.85f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.18f,
            BaseColorRgb: new Vector3(0.71f, 0.68f, 0.62f),
            AltColorRgb: new Vector3(0.58f, 0.55f, 0.50f),
            Roughness: 0.92f, Metallic: 0.0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "brick"));

        // WOOD PLANK: Warm honey cedar siding & floor decking — splits along planks, burns voxel-by-voxel!
        Register(new VoxelMaterialProps(
            VoxelMaterial.WoodPlank, "wood", "Cedar Plank",
            DensityKgPerM3: 620f, DurabilityHp: 78f,
            MortarSeamThresholdKpa: 46f, InternalFractureKpa: 92f,
            CompressionLimitKpa: 145f, CantileverSpanMeters: 2.1f,
            Flammability: 0.92f, BurnTimeSec: 5.5f, ThermalConductivity: 0.58f,
            BaseColorRgb: new Vector3(0.68f, 0.44f, 0.22f),
            AltColorRgb: new Vector3(0.52f, 0.31f, 0.14f),
            Roughness: 0.78f, Metallic: 0.0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: true, AudioBankId: "wood"));

        // WOOD BEAM: Heavy structural timber posts, joists & rafters — stronger load-bearing, slower burn
        Register(new VoxelMaterialProps(
            VoxelMaterial.WoodBeam, "wood", "Timber Beam",
            DensityKgPerM3: 740f, DurabilityHp: 135f,
            MortarSeamThresholdKpa: 88f, InternalFractureKpa: 165f,
            CompressionLimitKpa: 340f, CantileverSpanMeters: 3.1f,
            Flammability: 0.78f, BurnTimeSec: 8.5f, ThermalConductivity: 0.48f,
            BaseColorRgb: new Vector3(0.44f, 0.28f, 0.15f),
            AltColorRgb: new Vector3(0.32f, 0.19f, 0.10f),
            Roughness: 0.80f, Metallic: 0.0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: true, AudioBankId: "wood"));

        // CONCRETE: Heavy architectural poured concrete — tough compressive durability, heavy rubble
        Register(new VoxelMaterialProps(
            VoxelMaterial.Concrete, "concrete", "Concrete",
            DensityKgPerM3: 2400f, DurabilityHp: 265f,
            MortarSeamThresholdKpa: 195f, InternalFractureKpa: 310f,
            CompressionLimitKpa: 920f, CantileverSpanMeters: 2.45f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.22f,
            BaseColorRgb: new Vector3(0.75f, 0.74f, 0.71f),
            AltColorRgb: new Vector3(0.62f, 0.61f, 0.58f),
            Roughness: 0.85f, Metallic: 0.02f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "concrete"));

        // CONCRETE INTERIOR: Brighter warm plaster/concrete interior partitions & ceilings
        Register(new VoxelMaterialProps(
            VoxelMaterial.ConcreteInterior, "concrete", "Interior Concrete",
            DensityKgPerM3: 2050f, DurabilityHp: 155f,
            MortarSeamThresholdKpa: 115f, InternalFractureKpa: 185f,
            CompressionLimitKpa: 440f, CantileverSpanMeters: 1.95f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.20f,
            BaseColorRgb: new Vector3(0.84f, 0.82f, 0.78f),
            AltColorRgb: new Vector3(0.74f, 0.72f, 0.68f),
            Roughness: 0.84f, Metallic: 0.01f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "concrete"));

        // REBAR STEEL: Embedded reinforcing bars inside concrete slabs/columns
        // Tougher than surrounding concrete (exposes rebar on moderate blasts), but severs under heavy demolition & buckles once stripped!
        Register(new VoxelMaterialProps(
            VoxelMaterial.RebarSteel, "steel", "Rebar Steel",
            DensityKgPerM3: 7850f, DurabilityHp: 310f,
            MortarSeamThresholdKpa: 230f, InternalFractureKpa: 360f,
            CompressionLimitKpa: 1050f, CantileverSpanMeters: 2.75f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.75f,
            BaseColorRgb: new Vector3(0.36f, 0.31f, 0.29f),
            AltColorRgb: new Vector3(0.28f, 0.24f, 0.22f),
            Roughness: 0.54f, Metallic: 0.78f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "steel"));

        // STRUCTURAL STEEL: Dark anodized/riveted girders & heavy bridge trusses — extreme durability!
        Register(new VoxelMaterialProps(
            VoxelMaterial.StructuralSteel, "steel", "Structural Steel",
            DensityKgPerM3: 7850f, DurabilityHp: 780f,
            MortarSeamThresholdKpa: 680f, InternalFractureKpa: 1080f,
            CompressionLimitKpa: 3600f, CantileverSpanMeters: 5.40f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.80f,
            BaseColorRgb: new Vector3(0.24f, 0.28f, 0.34f),
            AltColorRgb: new Vector3(0.18f, 0.21f, 0.26f),
            Roughness: 0.36f, Metallic: 0.84f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "steel"));

        // GLASS: Translucent sky-reflective panes — ultra-fragile!
        Register(new VoxelMaterialProps(
            VoxelMaterial.Glass, "glass", "Glass",
            DensityKgPerM3: 2500f, DurabilityHp: 18f,
            MortarSeamThresholdKpa: 12f, InternalFractureKpa: 16f,
            CompressionLimitKpa: 22f, CantileverSpanMeters: 0.75f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.15f,
            BaseColorRgb: new Vector3(0.56f, 0.74f, 0.86f),
            AltColorRgb: new Vector3(0.44f, 0.63f, 0.78f),
            Roughness: 0.08f, Metallic: 0.12f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "glass"));

        // ROOF SHINGLE: Dark slate-charcoal architectural roof tiles
        Register(new VoxelMaterialProps(
            VoxelMaterial.RoofShingle, "wood", "Roof Shingle",
            DensityKgPerM3: 1150f, DurabilityHp: 62f,
            MortarSeamThresholdKpa: 36f, InternalFractureKpa: 64f,
            CompressionLimitKpa: 95f, CantileverSpanMeters: 1.1f,
            Flammability: 0.48f, BurnTimeSec: 7.5f, ThermalConductivity: 0.32f,
            BaseColorRgb: new Vector3(0.24f, 0.27f, 0.32f),
            AltColorRgb: new Vector3(0.18f, 0.20f, 0.25f),
            Roughness: 0.82f, Metallic: 0.05f,
            HasMortarUnitSeams: true, HasGrainUnitSeams: false, AudioBankId: "brick"));

        // ASPHALT: Dark aggregate bridge roadway deck
        Register(new VoxelMaterialProps(
            VoxelMaterial.Asphalt, "concrete", "Asphalt",
            DensityKgPerM3: 2320f, DurabilityHp: 225f,
            MortarSeamThresholdKpa: 165f, InternalFractureKpa: 255f,
            CompressionLimitKpa: 760f, CantileverSpanMeters: 2.2f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.24f,
            BaseColorRgb: new Vector3(0.22f, 0.23f, 0.26f),
            AltColorRgb: new Vector3(0.16f, 0.17f, 0.20f),
            Roughness: 0.90f, Metallic: 0.02f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "concrete"));

        // STONE: Heavy cut foundation & chimney masonry blocks (also mortar-bounded!)
        Register(new VoxelMaterialProps(
            VoxelMaterial.Stone, "concrete", "Cut Stone",
            DensityKgPerM3: 2650f, DurabilityHp: 330f,
            MortarSeamThresholdKpa: 120f, InternalFractureKpa: 395f,
            CompressionLimitKpa: 1350f, CantileverSpanMeters: 1.75f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.22f,
            BaseColorRgb: new Vector3(0.56f, 0.55f, 0.52f),
            AltColorRgb: new Vector3(0.45f, 0.44f, 0.41f),
            Roughness: 0.88f, Metallic: 0.02f,
            HasMortarUnitSeams: true, HasGrainUnitSeams: false, AudioBankId: "concrete"));

        // SHEET METAL: Aluminum curtain-wall mullions (dark anodized AltColorRgb), rooftop HVAC units & industrial shutters
        Register(new VoxelMaterialProps(
            VoxelMaterial.SheetMetal, "steel", "Sheet Metal",
            DensityKgPerM3: 3200f, DurabilityHp: 185f,
            MortarSeamThresholdKpa: 135f, InternalFractureKpa: 245f,
            CompressionLimitKpa: 580f, CantileverSpanMeters: 3.25f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.72f,
            BaseColorRgb: new Vector3(0.56f, 0.60f, 0.65f),
            AltColorRgb: new Vector3(0.22f, 0.26f, 0.32f),
            Roughness: 0.40f, Metallic: 0.78f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "steel"));

        // CHARRED WOOD: Deeply charred burning timber before turning to ash
        Register(new VoxelMaterialProps(
            VoxelMaterial.CharredWood, "wood", "Charred Wood",
            DensityKgPerM3: 380f, DurabilityHp: 28f,
            MortarSeamThresholdKpa: 18f, InternalFractureKpa: 32f,
            CompressionLimitKpa: 45f, CantileverSpanMeters: 0.75f,
            Flammability: 0.98f, BurnTimeSec: 2.5f, ThermalConductivity: 0.65f,
            BaseColorRgb: new Vector3(0.11f, 0.09f, 0.08f),
            AltColorRgb: new Vector3(0.07f, 0.06f, 0.05f),
            Roughness: 0.95f, Metallic: 0.0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: true, AudioBankId: "wood"));

        // GRASS TOP: Lush sunlit meadow turf with overhanging grass lip over dark soil — 100% breakable terrain!
        Register(new VoxelMaterialProps(
            VoxelMaterial.GrassTop, "wood", "Meadow Grass",
            DensityKgPerM3: 1380f, DurabilityHp: 46f,
            MortarSeamThresholdKpa: 26f, InternalFractureKpa: 52f,
            CompressionLimitKpa: 460f, CantileverSpanMeters: 1.40f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.16f,
            BaseColorRgb: new Vector3(0.26f, 0.51f, 0.17f),
            AltColorRgb: new Vector3(0.37f, 0.58f, 0.21f),
            Roughness: 0.90f, Metallic: 0.0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "concrete"));

        // DIRT SOIL: Rich compacted loam & pebbled earthen subsoil — blasts, anvils, and C4 dig true 3D craters!
        Register(new VoxelMaterialProps(
            VoxelMaterial.DirtSoil, "brick", "Earth Soil",
            DensityKgPerM3: 1620f, DurabilityHp: 58f,
            MortarSeamThresholdKpa: 32f, InternalFractureKpa: 68f,
            CompressionLimitKpa: 540f, CantileverSpanMeters: 1.35f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.18f,
            BaseColorRgb: new Vector3(0.38f, 0.26f, 0.16f),
            AltColorRgb: new Vector3(0.26f, 0.18f, 0.11f),
            Roughness: 0.94f, Metallic: 0.0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "concrete"));

        // TREE BARK: Deeply furrowed oak/pine trunks & boughs — sturdy enough for tall canopies, chops & burns cleanly!
        Register(new VoxelMaterialProps(
            VoxelMaterial.TreeBark, "wood", "Tree Bark",
            DensityKgPerM3: 690f, DurabilityHp: 112f,
            MortarSeamThresholdKpa: 68f, InternalFractureKpa: 135f,
            CompressionLimitKpa: 380f, CantileverSpanMeters: 3.60f,
            Flammability: 0.84f, BurnTimeSec: 7.0f, ThermalConductivity: 0.54f,
            BaseColorRgb: new Vector3(0.33f, 0.22f, 0.14f),
            AltColorRgb: new Vector3(0.22f, 0.15f, 0.10f),
            Roughness: 0.88f, Metallic: 0.0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: true, AudioBankId: "wood"));

        // LEAF FOLIAGE: Lightweight dappled forest canopy — highly flammable, fragile to blasts, lush green variation!
        Register(new VoxelMaterialProps(
            VoxelMaterial.LeafFoliage, "wood", "Tree Foliage",
            DensityKgPerM3: 165f, DurabilityHp: 24f,
            MortarSeamThresholdKpa: 14f, InternalFractureKpa: 26f,
            CompressionLimitKpa: 140f, CantileverSpanMeters: 3.45f,
            Flammability: 0.96f, BurnTimeSec: 3.4f, ThermalConductivity: 0.72f,
            BaseColorRgb: new Vector3(0.19f, 0.45f, 0.15f),
            AltColorRgb: new Vector3(0.11f, 0.30f, 0.11f),
            Roughness: 0.84f, Metallic: 0.0f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "wood"));

        // MOSSY STONE: Weathered castle & rural fieldstone masonry with lush moss-crevice patina
        Register(new VoxelMaterialProps(
            VoxelMaterial.MossyStone, "concrete", "Mossy Stone",
            DensityKgPerM3: 2600f, DurabilityHp: 310f,
            MortarSeamThresholdKpa: 112f, InternalFractureKpa: 370f,
            CompressionLimitKpa: 1300f, CantileverSpanMeters: 1.85f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.22f,
            BaseColorRgb: new Vector3(0.47f, 0.50f, 0.45f),
            AltColorRgb: new Vector3(0.32f, 0.41f, 0.30f),
            Roughness: 0.90f, Metallic: 0.01f,
            HasMortarUnitSeams: true, HasGrainUnitSeams: false, AudioBankId: "concrete"));

        // CRYO ICE: Flash-frozen brittle crystalline ice — shatters like glass in connected cascades!
        Register(new VoxelMaterialProps(
            VoxelMaterial.CryoIce, "glass", "Cryo Ice",
            DensityKgPerM3: 920f, DurabilityHp: 16f,
            MortarSeamThresholdKpa: 10f, InternalFractureKpa: 14f,
            CompressionLimitKpa: 28f, CantileverSpanMeters: 0.90f,
            Flammability: 0f, BurnTimeSec: 0f, ThermalConductivity: 0.40f,
            BaseColorRgb: new Vector3(0.66f, 0.90f, 0.99f),
            AltColorRgb: new Vector3(0.42f, 0.78f, 0.96f),
            Roughness: 0.14f, Metallic: 0.08f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "glass"));

        // CAR PAINT RED: Glossy automotive crimson clearcoat (Sedan & Tanker safety stripes)
        Register(new VoxelMaterialProps(
            VoxelMaterial.CarPaintRed, "steel", "Crimson Auto Body",
            DensityKgPerM3: 1450f, DurabilityHp: 115f,
            MortarSeamThresholdKpa: 68f, InternalFractureKpa: 138f,
            CompressionLimitKpa: 520f, CantileverSpanMeters: 2.60f,
            Flammability: 0.15f, BurnTimeSec: 9.0f, ThermalConductivity: 0.65f,
            BaseColorRgb: new Vector3(0.76f, 0.12f, 0.12f),
            AltColorRgb: new Vector3(0.56f, 0.07f, 0.08f),
            Roughness: 0.20f, Metallic: 0.48f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "steel"));

        // CAR PAINT BLUE: Metallic deep cobalt automotive body (Pickup Truck)
        Register(new VoxelMaterialProps(
            VoxelMaterial.CarPaintBlue, "steel", "Cobalt Auto Body",
            DensityKgPerM3: 1520f, DurabilityHp: 135f,
            MortarSeamThresholdKpa: 82f, InternalFractureKpa: 158f,
            CompressionLimitKpa: 580f, CantileverSpanMeters: 2.75f,
            Flammability: 0.12f, BurnTimeSec: 9.5f, ThermalConductivity: 0.65f,
            BaseColorRgb: new Vector3(0.11f, 0.30f, 0.60f),
            AltColorRgb: new Vector3(0.08f, 0.21f, 0.44f),
            Roughness: 0.22f, Metallic: 0.52f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "steel"));

        // CAR PAINT WHITE / CHROME: Pearl-white semi cab & gleaming brushed stainless tanker body
        Register(new VoxelMaterialProps(
            VoxelMaterial.CarPaintWhite, "steel", "Chrome / White Auto",
            DensityKgPerM3: 1850f, DurabilityHp: 145f,
            MortarSeamThresholdKpa: 88f, InternalFractureKpa: 170f,
            CompressionLimitKpa: 640f, CantileverSpanMeters: 2.85f,
            Flammability: 0.05f, BurnTimeSec: 12.0f, ThermalConductivity: 0.72f,
            BaseColorRgb: new Vector3(0.92f, 0.93f, 0.95f),
            AltColorRgb: new Vector3(0.68f, 0.72f, 0.77f),
            Roughness: 0.20f, Metallic: 0.66f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "steel"));

        // RUBBER TIRE: Deep matte vulcanized tread rubber for diagonal beveled vehicle wheels
        Register(new VoxelMaterialProps(
            VoxelMaterial.RubberTire, "wood", "Rubber Tire",
            DensityKgPerM3: 1120f, DurabilityHp: 72f,
            MortarSeamThresholdKpa: 44f, InternalFractureKpa: 86f,
            CompressionLimitKpa: 420f, CantileverSpanMeters: 1.60f,
            Flammability: 0.55f, BurnTimeSec: 11.0f, ThermalConductivity: 0.25f,
            BaseColorRgb: new Vector3(0.11f, 0.12f, 0.14f),
            AltColorRgb: new Vector3(0.08f, 0.09f, 0.10f),
            Roughness: 0.92f, Metallic: 0.02f,
            HasMortarUnitSeams: false, HasGrainUnitSeams: false, AudioBankId: "concrete"));
    }

    private static void Register(VoxelMaterialProps props)
    {
        Table[(int)props.Material] = props;
    }

    public static ref readonly VoxelMaterialProps Get(VoxelMaterial mat) =>
        ref Table[(int)mat < Table.Length ? (int)mat : 0];

    public static Vector3 EvaluateAlbedo(VoxelMaterial mat, byte colorVar, int charLevel, int sootLevel)
    {
        ref readonly var p = ref Get(mat);
        float t = colorVar / 255.0f;
        Vector3 col = Vector3.Lerp(p.BaseColorRgb, p.AltColorRgb, t);

        if (sootLevel > 0)
        {
            float s = Math.Clamp(sootLevel / 3.0f, 0f, 1f) * 0.45f;
            col = Vector3.Lerp(col, new Vector3(0.08f, 0.08f, 0.09f), s);
        }

        if (charLevel > 0)
        {
            float c = Math.Clamp(charLevel / 15.0f, 0f, 1f) * 0.85f;
            col = Vector3.Lerp(col, new Vector3(0.06f, 0.05f, 0.045f), c);
        }

        return col;
    }

    public static Vector3 GetDustTint(VoxelMaterial mat) => mat switch
    {
        VoxelMaterial.Brick or VoxelMaterial.Mortar => new Vector3(0.76f, 0.45f, 0.32f),
        VoxelMaterial.WoodPlank or VoxelMaterial.WoodBeam or VoxelMaterial.TreeBark => new Vector3(0.66f, 0.50f, 0.34f),
        VoxelMaterial.CharredWood => new Vector3(0.22f, 0.20f, 0.19f),
        VoxelMaterial.GrassTop => new Vector3(0.42f, 0.56f, 0.26f),
        VoxelMaterial.DirtSoil => new Vector3(0.48f, 0.34f, 0.22f),
        VoxelMaterial.LeafFoliage => new Vector3(0.32f, 0.54f, 0.22f),
        VoxelMaterial.MossyStone => new Vector3(0.56f, 0.60f, 0.52f),
        VoxelMaterial.Glass => new Vector3(0.76f, 0.86f, 0.92f),
        VoxelMaterial.CryoIce => new Vector3(0.74f, 0.94f, 1.00f),
        VoxelMaterial.CarPaintRed => new Vector3(0.78f, 0.22f, 0.20f),
        VoxelMaterial.CarPaintBlue => new Vector3(0.24f, 0.42f, 0.72f),
        VoxelMaterial.CarPaintWhite => new Vector3(0.84f, 0.86f, 0.90f),
        VoxelMaterial.RubberTire => new Vector3(0.18f, 0.18f, 0.20f),
        VoxelMaterial.StructuralSteel or VoxelMaterial.RebarSteel or VoxelMaterial.SheetMetal => new Vector3(0.42f, 0.45f, 0.50f),
        VoxelMaterial.Asphalt or VoxelMaterial.RoofShingle => new Vector3(0.32f, 0.33f, 0.36f),
        _ => new Vector3(0.76f, 0.74f, 0.70f)
    };
}
