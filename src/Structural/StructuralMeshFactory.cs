using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Render;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Structural;

/// <summary>
/// Physics layer bitmasks matching project.godot [layer_names].
/// </summary>
public static class StructuralLayers
{
    public const uint Baseplate = 1u << 0;       // Layer 1
    public const uint StaticStructure = 1u << 1; // Layer 2
    public const uint CompoundIsland = 1u << 2;  // Layer 3
    public const uint VoronoiShard = 1u << 3;    // Layer 4
    public const uint InteractiveProp = 1u << 4; // Layer 5
    public const uint ToolProjectile = 1u << 5;  // Layer 6
    public const uint WaterProxy = 1u << 6;      // Layer 7

    public const uint IslandMask = Baseplate | StaticStructure | CompoundIsland | VoronoiShard | InteractiveProp | ToolProjectile;
    public const uint ShardMask = Baseplate | StaticStructure | CompoundIsland | VoronoiShard | InteractiveProp | ToolProjectile;
}

/// <summary>
/// Canonical multi-surface material roles authored in Blender GLBs and mapped to PbrMaterialFactory.
/// </summary>
public enum SurfaceSlotRole : byte
{
    OuterFacade = 0,
    FractureInterior = 1,
    Rebar = 2,
    FrameMetal = 3,
    GlassPane = 4,
    AsphaltRoad = 5,
    RoofShingle = 6,
    RoofMembrane = 7
}

public enum SeamJoinKind : byte
{
    None = 0,
    SolidWall = 1,
    CurtainWall = 2
}

public sealed class SeamJoinerTemplate
{
    public required Mesh MainMesh { get; init; }
    public required SurfaceSlotRole[] SurfaceRoles { get; init; }
    public Mesh? GlassPaneMesh { get; init; }
    public required Shape3D CollisionShape { get; init; }
    public Transform3D ShapeTransform { get; init; } = Transform3D.Identity;
}

public sealed class TrimmedFloorSlabTemplate
{
    public required Mesh MainMesh { get; init; }
    public required SurfaceSlotRole[] SurfaceRoles { get; init; }
    public required Shape3D CollisionShape { get; init; }
    public Transform3D ShapeTransform { get; init; } = Transform3D.Identity;
}

public sealed class SpannedRoofTemplate
{
    public required Mesh MainMesh { get; init; }
    public required SurfaceSlotRole[] SurfaceRoles { get; init; }
    public required Shape3D CollisionShape { get; init; }
    public Transform3D ShapeTransform { get; init; } = Transform3D.Identity;
}

public sealed class IntactPieceTemplate
{
    public required Mesh MainMesh { get; init; }
    public required SurfaceSlotRole[] MainSurfaceRoles { get; init; }
    public Transform3D MainTransform { get; init; } = Transform3D.Identity;
    public required Shape3D CollisionShape { get; init; }
    public Transform3D ShapeTransform { get; init; } = Transform3D.Identity;

    public Mesh? GlassPaneMesh { get; init; }
    public Transform3D GlassTransform { get; init; } = Transform3D.Identity;
    public Shape3D? GlassCollisionShape { get; init; }
    public Transform3D GlassShapeTransform { get; init; } = Transform3D.Identity;
    public Aabb? GlassAabb { get; init; }
}

public sealed class FractureChunkTemplate
{
    public required Mesh ChunkMesh { get; init; }
    public required SurfaceSlotRole[] SurfaceRoles { get; init; }
    public required Shape3D ChunkShape { get; init; }
    public Vector3 LocalOffset { get; init; }
    public float MassFraction { get; init; } = 0.125f;
    public float BoundingRadius { get; init; } = 0.25f;
}

/// <summary>
/// Loads and caches multi-surface intact, sharp triangular Voronoi-fractured .glb meshes,
/// flush wall-to-pillar/corner seam-joiner extensions, flush perimeter-trimmed roof slabs,
/// ridge-bridging Craftsman gable roofs, and unit-scale Stage 2/3 recursive sub-shards.
/// </summary>
public sealed class StructuralMeshFactory
{
    public const string GlassPaneFracturePath = "res://assets/meshes/fractured/glass_pane_frac_a.glb";
    private const float JoltShrinkMargin = 0.006f;

    private readonly Dictionary<string, IntactPieceTemplate> _intactCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FractureChunkTemplate[]> _fractureCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, SeamJoinerTemplate> _seamJoinerCache = new();
    private readonly Dictionary<int, TrimmedFloorSlabTemplate> _trimmedSlabCache = new();
    private readonly Dictionary<int, SpannedRoofTemplate> _spannedRoofCache = new();
    private readonly Dictionary<string, FractureChunkTemplate[]> _subShardCache = new(StringComparer.OrdinalIgnoreCase);

    public static Vector3 ToGodot(NumVec3 v) => new(v.X, v.Y, v.Z);
    public static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);

    public static float RotYToRadians(int rotY) =>
        -(((rotY % 4) + 4) % 4) * (Mathf.Pi * 0.5f);

    public static float GetSolidCoreHalfExtent()
    {
        int sizeMeters = SandboxServices.Instance?.TestbedPlate?.SizeMeters
            ?? SandboxServices.Instance?.Catalog?.Atmosphere.BaseplateSizeMeters
            ?? 64;
        return Mathf.Max(8.0f, sizeMeters * 0.5f);
    }

    public static bool IsPastHologramFrontier(Vector3 worldPos, float halfCore) =>
        Mathf.Max(Mathf.Abs(worldPos.X), Mathf.Abs(worldPos.Z)) > halfCore + 1.0f;

    public static bool ShouldIncludeRebar(MaterialSpec mat) =>
        mat.Id.Equals("concrete", StringComparison.OrdinalIgnoreCase)
        || mat.FractureStyle == FractureArchetype.Slab;

    public static string ResolveFractureMaterialFamily(MaterialSpec mat)
    {
        if (mat.Id.Equals("brick", StringComparison.OrdinalIgnoreCase)) return "brick";
        if (mat.Id.Equals("wood", StringComparison.OrdinalIgnoreCase)) return "wood";
        if (mat.Id.Equals("concrete", StringComparison.OrdinalIgnoreCase)) return "concrete";
        if (mat.Id.Equals("steel", StringComparison.OrdinalIgnoreCase)) return "steel";
        if (mat.Id.Equals("glass", StringComparison.OrdinalIgnoreCase)) return "glass";

        return mat.FractureStyle switch
        {
            FractureArchetype.Masonry => "brick",
            FractureArchetype.Splinter => "wood",
            FractureArchetype.Slab => "concrete",
            FractureArchetype.MetalBend => "steel",
            FractureArchetype.GlassShatter => "glass",
            _ => "concrete"
        };
    }

    public static Color GetMaterialDustTint(MaterialSpec mat)
    {
        if (mat.Id.Equals("concrete", StringComparison.OrdinalIgnoreCase))
            return new Color(0.76f, 0.75f, 0.72f, 1.0f);
        if (mat.Id.Equals("brick", StringComparison.OrdinalIgnoreCase))
            return new Color(0.75f, 0.44f, 0.34f, 1.0f);
        if (mat.Id.Equals("wood", StringComparison.OrdinalIgnoreCase))
            return new Color(0.70f, 0.56f, 0.38f, 1.0f);
        if (mat.Id.Equals("steel", StringComparison.OrdinalIgnoreCase))
            return new Color(0.52f, 0.56f, 0.62f, 1.0f);
        if (mat.Id.Equals("glass", StringComparison.OrdinalIgnoreCase))
            return new Color(0.84f, 0.92f, 0.96f, 1.0f);

        try
        {
            Color baseCol = Color.FromHtml(mat.AlbedoHex);
            return baseCol.Lerp(new Color(0.74f, 0.72f, 0.69f, 1.0f), 0.45f);
        }
        catch
        {
            return new Color(0.75f, 0.74f, 0.71f, 1.0f);
        }
    }

    public static float GetMaterialDustIntensityScale(MaterialSpec mat) => mat.FractureStyle switch
    {
        FractureArchetype.Slab => 1.15f,
        FractureArchetype.Masonry => 1.25f,
        FractureArchetype.Splinter => 0.72f,
        FractureArchetype.MetalBend => 0.38f,
        FractureArchetype.GlassShatter => 0.32f,
        _ => 0.90f
    };

    public static void ApplyInstanceThermalStress(
        GeometryInstance3D inst,
        float charAmount,
        float sootAmount,
        float wetness,
        float stressRatio,
        bool localTriplanar = false,
        float damageRatio = 0f,
        Vector3? localTriplanarOffset = null)
    {
        inst.SetInstanceShaderParameter("u_char", Mathf.Clamp(charAmount, 0f, 1f));
        inst.SetInstanceShaderParameter("u_soot", Mathf.Clamp(sootAmount, 0f, 1f));
        inst.SetInstanceShaderParameter("u_wetness", Mathf.Clamp(wetness, 0f, 1f));
        inst.SetInstanceShaderParameter("u_stress_ratio", Mathf.Clamp(stressRatio, 0f, 1.5f));
        inst.SetInstanceShaderParameter("u_damage_ratio", Mathf.Clamp(damageRatio, 0f, 1f));
        inst.SetInstanceShaderParameter("u_local_triplanar", localTriplanar ? 1.0f : 0.0f);
        if (localTriplanarOffset.HasValue)
        {
            inst.SetInstanceShaderParameter("u_local_triplanar_offset", localTriplanarOffset.Value);
        }
    }

    public static Material GetSharedPbrMaterial(MaterialSpec spec, SurfaceSlotRole role)
    {
        try
        {
            return role switch
            {
                SurfaceSlotRole.GlassPane => PbrMaterialFactory.GetGlassPaneMaterial(),
                SurfaceSlotRole.FractureInterior => PbrMaterialFactory.GetInteriorFractureMaterial(spec),
                SurfaceSlotRole.Rebar => PbrMaterialFactory.GetRebarMaterial(),
                SurfaceSlotRole.FrameMetal => PbrMaterialFactory.GetFrameMetalMaterial(),
                SurfaceSlotRole.AsphaltRoad => PbrMaterialFactory.GetAsphaltRoadMaterial(),
                SurfaceSlotRole.RoofShingle => spec.Id.Equals("glass", StringComparison.OrdinalIgnoreCase) || spec.Transmission > 0.25f
                    ? PbrMaterialFactory.GetGlassPaneMaterial()
                    : PbrMaterialFactory.GetRoofShingleMaterial(spec),
                SurfaceSlotRole.RoofMembrane => ResolveRoofMembraneMaterial(spec),
                _ => PbrMaterialFactory.GetMaterial(spec)
            };
        }
        catch
        {
            return BuildFallbackStandardMaterial(spec, role);
        }
    }

    private static Material ResolveRoofMembraneMaterial(MaterialSpec spec)
    {
        // Glass skylights and warm wood/brick floors preserve their own architectural material;
        // concrete & steel commercial slabs render weathered dark commercial EPDM/gravel flat-roof membrane.
        if (spec.Id.Equals("glass", StringComparison.OrdinalIgnoreCase) || spec.Transmission > 0.25f)
            return PbrMaterialFactory.GetGlassPaneMaterial();
        if (spec.Id.Equals("wood", StringComparison.OrdinalIgnoreCase) || spec.Id.Equals("brick", StringComparison.OrdinalIgnoreCase))
            return PbrMaterialFactory.GetMaterial(spec);
        return PbrMaterialFactory.GetRoofMembraneMaterial();
    }

    public static Material GetSharedPbrMaterial(MaterialSpec spec, bool isGlassPane = false) =>
        GetSharedPbrMaterial(spec, isGlassPane ? SurfaceSlotRole.GlassPane : SurfaceSlotRole.OuterFacade);

    /// <summary>
    /// Assigns per-surface PBR materials cleanly without clobbering multi-slot meshes via MaterialOverride.
    /// </summary>
    public static void ApplySurfaceMaterials(
        MeshInstance3D meshInst,
        SurfaceSlotRole[]? surfaceRoles,
        MaterialSpec spec,
        bool isGlassPane = false)
    {
        if (meshInst == null || !GodotObject.IsInstanceValid(meshInst)) return;

        meshInst.MaterialOverride = null;
        Mesh? mesh = meshInst.Mesh;
        if (mesh == null) return;

        int surfCount = mesh.GetSurfaceCount();
        for (int s = 0; s < surfCount; s++)
        {
            SurfaceSlotRole role;
            if (isGlassPane)
            {
                role = SurfaceSlotRole.GlassPane;
            }
            else if (surfaceRoles != null && s < surfaceRoles.Length)
            {
                role = surfaceRoles[s];
            }
            else
            {
                role = SurfaceSlotRole.OuterFacade;
            }

            meshInst.SetSurfaceOverrideMaterial(s, GetSharedPbrMaterial(spec, role));
        }
    }

    private static StandardMaterial3D BuildFallbackStandardMaterial(MaterialSpec spec, SurfaceSlotRole role)
    {
        switch (role)
        {
            case SurfaceSlotRole.Rebar:
                return new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.24f, 0.17f, 0.14f, 1.0f),
                    Roughness = 0.72f,
                    Metallic = 0.76f
                };

            case SurfaceSlotRole.FrameMetal:
                return new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.14f, 0.16f, 0.19f, 1.0f),
                    Roughness = 0.34f,
                    Metallic = 0.85f
                };

            case SurfaceSlotRole.AsphaltRoad:
                return new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.16f, 0.17f, 0.19f, 1.0f),
                    Roughness = 0.88f,
                    Metallic = 0.02f
                };

            case SurfaceSlotRole.RoofShingle:
                return new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.21f, 0.23f, 0.26f, 1.0f),
                    Roughness = 0.86f,
                    Metallic = 0.04f
                };

            case SurfaceSlotRole.RoofMembrane:
                return new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.27f, 0.29f, 0.32f, 1.0f),
                    Roughness = 0.90f,
                    Metallic = 0.02f
                };

            case SurfaceSlotRole.FractureInterior:
            {
                Color baseCol = Color.FromHtml(spec.AlbedoHex);
                return new StandardMaterial3D
                {
                    AlbedoColor = baseCol.Lerp(new Color(0.72f, 0.70f, 0.66f, 1.0f), 0.25f),
                    Roughness = Mathf.Clamp(spec.Roughness + 0.12f, 0.25f, 0.98f),
                    Metallic = spec.Metallic * 0.5f
                };
            }

            case SurfaceSlotRole.GlassPane:
            {
                return new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.60f, 0.84f, 0.92f, 0.36f),
                    Roughness = 0.06f,
                    Metallic = 0.08f,
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha
                };
            }

            default:
            {
                var mat = new StandardMaterial3D
                {
                    AlbedoColor = Color.FromHtml(spec.AlbedoHex),
                    Roughness = spec.Roughness,
                    Metallic = spec.Metallic
                };
                if (spec.Transmission > 0.1f)
                {
                    mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                    var c = mat.AlbedoColor;
                    c.A = Mathf.Clamp(1.0f - spec.Transmission * 0.72f, 0.22f, 0.85f);
                    mat.AlbedoColor = c;
                }
                return mat;
            }
        }
    }

    public void ClearCaches()
    {
        _intactCache.Clear();
        _fractureCache.Clear();
        _seamJoinerCache.Clear();
        _trimmedSlabCache.Clear();
        _spannedRoofCache.Clear();
        _subShardCache.Clear();
    }

    /// <summary>
    /// Returns a cached flush architectural seam-joiner wing extending a wall/window/curtain/door
    /// from its local end (x = +-1.0m) smoothly into an adjacent pillar, perpendicular wall corner,
    /// or truss_span so buildings have ZERO air gaps beside columns or at 90-degree corners.
    /// </summary>
    public SeamJoinerTemplate GetSeamJoinerTemplate(SeamJoinKind kind, bool positiveX, bool toPerpendicularWall)
    {
        int key = ((int)kind << 2) | (positiveX ? 2 : 0) | (toPerpendicularWall ? 1 : 0);
        if (_seamJoinerCache.TryGetValue(key, out var cached))
            return cached;

        float sign = positiveX ? 1.0f : -1.0f;
        // Start 4mm inside wall end (+-1.0m) for zero butt seam; stop cleanly inside the 0.42m pillar core
        // (+-1.90m, 11cm past pillar face at +-1.79m) so perpendicular walls meeting at a corner never poke through!
        float xInner = 0.996f * sign;
        float xOuter = (toPerpendicularWall ? 1.960f : 1.900f) * sign;
        float width = Mathf.Abs(xOuter - xInner);
        float xCenter = (xInner + xOuter) * 0.5f;

        // Collision box stops strictly before the 0.42m pillar face (+-1.79m) so players can still
        // select/rip the corner pillar itself while projectiles/water cannot sneak through the gap.
        const float colWidth = 0.70f;
        float colCenterX = (1.00f + colWidth * 0.5f) * sign;

        SeamJoinerTemplate tmpl;
        if (kind == SeamJoinKind.CurtainWall)
        {
            var arrMesh = new ArrayMesh();

            // Surface 0: OuterFacade spandrel band matching Wave 8 0.24m curtain_wall.glb (inset 4mm to avoid Z-fight)
            var stOuter = new SurfaceTool();
            stOuter.Begin(Mesh.PrimitiveType.Triangles);
            AppendBeveledBox(stOuter, new Vector3(width, 0.256f, 0.232f), 0.008f, new Vector3(xCenter, 0.128f, 0f));
            stOuter.Commit(arrMesh);

            // Surface 1: FrameMetal slim dark-anodized horizontal rails + intermediate vertical mullion
            var stMetal = new SurfaceTool();
            stMetal.Begin(Mesh.PrimitiveType.Triangles);
            AppendBeveledBox(stMetal, new Vector3(width, 0.044f, 0.204f), 0.004f, new Vector3(xCenter, 0.28f, 0f));
            AppendBeveledBox(stMetal, new Vector3(width, 0.038f, 0.172f), 0.004f, new Vector3(xCenter, 1.24f, 0f));
            AppendBeveledBox(stMetal, new Vector3(width, 0.044f, 0.204f), 0.004f, new Vector3(xCenter, 1.976f, 0f));
            // Intermediate vertical mullion matching curtain_wall's architectural bay rhythm
            AppendBeveledBox(stMetal, new Vector3(0.042f, 1.72f, 0.184f), 0.004f, new Vector3(xCenter, 1.13f, 0f));
            stMetal.Commit(arrMesh);

            // Continuous recessed GlassPane glazing running smoothly into the corner column
            var glassMesh = BuildBeveledBoxMesh(new Vector3(width, 1.68f, 0.036f), 0.003f, new Vector3(xCenter, 1.13f, 0f));

            tmpl = new SeamJoinerTemplate
            {
                MainMesh = arrMesh,
                SurfaceRoles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FrameMetal],
                GlassPaneMesh = glassMesh,
                CollisionShape = new BoxShape3D { Size = new Vector3(colWidth, 1.98f, 0.23f) },
                ShapeTransform = new Transform3D(Basis.Identity, new Vector3(colCenterX, 1.0f, 0f))
            };
        }
        else
        {
            // Flush full-height OuterFacade masonry/concrete/wood extension wing (0.272m thick, 4mm Z-inset)
            var solidMesh = BuildBeveledBoxMesh(
                new Vector3(width, 1.996f, 0.272f),
                0.010f,
                new Vector3(xCenter, 0.998f, 0f)
            );

            tmpl = new SeamJoinerTemplate
            {
                MainMesh = solidMesh,
                SurfaceRoles = [SurfaceSlotRole.OuterFacade],
                GlassPaneMesh = null,
                CollisionShape = new BoxShape3D { Size = new Vector3(colWidth, 1.98f, 0.27f) },
                ShapeTransform = new Transform3D(Basis.Identity, new Vector3(colCenterX, 1.0f, 0f))
            };
        }

        _seamJoinerCache[key] = tmpl;
        return tmpl;
    }

    /// <summary>
    /// Returns a cached architectural perimeter-trimmed floor_slab mesh &amp; matching Jolt collider.
    /// trimMask bits (in slab-local space): bit0 = -X, bit1 = +X, bit2 = -Z, bit3 = +Z.
    /// Untrimmed sides stay flush at +-1.000m to weld cleanly into interior roof slabs;
    /// trimmed exterior sides pull in to +-0.260m (flush 5cm cornice right over 0.42m corner pilasters)
    /// and optionally raise a crisp 0.155m-tall x 0.16m-thick OuterFacade cast-concrete parapet coping lip.
    /// </summary>
    public TrimmedFloorSlabTemplate GetTrimmedFloorSlabTemplate(int trimMask, bool addParapet = true)
    {
        int mask = trimMask & 0xF;
        int key = (mask << 1) | (addParapet ? 1 : 0);
        if (_trimmedSlabCache.TryGetValue(key, out var cached))
            return cached;

        bool trimNegX = (mask & 1) != 0;
        bool trimPosX = (mask & 2) != 0;
        bool trimNegZ = (mask & 4) != 0;
        bool trimPosZ = (mask & 8) != 0;

        // Crisp 5cm architectural cornice outside 0.42m corner pilasters (+-0.210m) — zero mushroom overhang!
        float minX = trimNegX ? -0.260f : -1.000f;
        float maxX = trimPosX ? +0.260f : +1.000f;
        float minZ = trimNegZ ? -0.260f : -1.000f;
        float maxZ = trimPosZ ? +0.260f : +1.000f;

        float sizeX = Mathf.Max(0.24f, maxX - minX);
        float sizeZ = Mathf.Max(0.24f, maxZ - minZ);
        float centerX = (minX + maxX) * 0.5f;
        float centerZ = (minZ + maxZ) * 0.5f;

        const float slabH = 0.256f;
        const float parapetH = 0.155f;
        const float parapetT = 0.160f;

        var arrMesh = new ArrayMesh();

        // Surface 0: OuterFacade structural concrete slab body + flush rooftop parapet coping lip
        var stOuter = new SurfaceTool();
        stOuter.Begin(Mesh.PrimitiveType.Triangles);
        AppendBeveledBox(stOuter, new Vector3(sizeX, slabH, sizeZ), 0.010f, new Vector3(centerX, slabH * 0.5f, centerZ));

        if (addParapet)
        {
            float copingCenterY = slabH + parapetH * 0.5f - 0.004f;
            float copingH = parapetH + 0.004f;

            // -X and +X parapet rails span full Z range [minZ..maxZ]
            if (trimNegX)
            {
                AppendBeveledBox(
                    stOuter,
                    new Vector3(parapetT, copingH, sizeZ),
                    0.010f,
                    new Vector3(minX + parapetT * 0.5f, copingCenterY, centerZ)
                );
            }
            if (trimPosX)
            {
                AppendBeveledBox(
                    stOuter,
                    new Vector3(parapetT, copingH, sizeZ),
                    0.010f,
                    new Vector3(maxX - parapetT * 0.5f, copingCenterY, centerZ)
                );
            }

            // -Z and +Z parapet rails clamp cleanly inside any -X/+X corner rails (zero corner Z-fighting!)
            float zRailMinX = trimNegX ? minX + parapetT - 0.004f : minX;
            float zRailMaxX = trimPosX ? maxX - parapetT + 0.004f : maxX;
            float zRailW = zRailMaxX - zRailMinX;
            if (zRailW > 0.04f)
            {
                float zRailCenterX = (zRailMinX + zRailMaxX) * 0.5f;
                if (trimNegZ)
                {
                    AppendBeveledBox(
                        stOuter,
                        new Vector3(zRailW, copingH, parapetT),
                        0.010f,
                        new Vector3(zRailCenterX, copingCenterY, minZ + parapetT * 0.5f)
                    );
                }
                if (trimPosZ)
                {
                    AppendBeveledBox(
                        stOuter,
                        new Vector3(zRailW, copingH, parapetT),
                        0.010f,
                        new Vector3(zRailCenterX, copingCenterY, maxZ - parapetT * 0.5f)
                    );
                }
            }
        }
        stOuter.Commit(arrMesh);

        // Surface 1: RoofMembrane commercial dark EPDM/gravel flat-roof deck flush with untrimmed interior edges
        float memMinX = trimNegX ? (addParapet ? minX + parapetT - 0.006f : minX + 0.012f) : -0.996f;
        float memMaxX = trimPosX ? (addParapet ? maxX - parapetT + 0.006f : maxX - 0.012f) : +0.996f;
        float memMinZ = trimNegZ ? (addParapet ? minZ + parapetT - 0.006f : minZ + 0.012f) : -0.996f;
        float memMaxZ = trimPosZ ? (addParapet ? maxZ - parapetT + 0.006f : maxZ - 0.012f) : +0.996f;

        SurfaceSlotRole[] roles;
        float memW = memMaxX - memMinX;
        float memD = memMaxZ - memMinZ;
        if (memW > 0.05f && memD > 0.05f)
        {
            var stMem = new SurfaceTool();
            stMem.Begin(Mesh.PrimitiveType.Triangles);
            AppendBeveledBox(
                stMem,
                new Vector3(memW, 0.014f, memD),
                0.002f,
                new Vector3((memMinX + memMaxX) * 0.5f, 0.256f, (memMinZ + memMaxZ) * 0.5f)
            );
            stMem.Commit(arrMesh);
            roles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.RoofMembrane];
        }
        else
        {
            roles = [SurfaceSlotRole.OuterFacade];
        }

        float colH = addParapet ? (slabH + parapetH * 0.65f) : slabH;
        var tmpl = new TrimmedFloorSlabTemplate
        {
            MainMesh = arrMesh,
            SurfaceRoles = roles,
            CollisionShape = new BoxShape3D { Size = new Vector3(sizeX, colH, sizeZ) },
            ShapeTransform = new Transform3D(Basis.Identity, new Vector3(centerX, colH * 0.5f, centerZ))
        };

        _trimmedSlabCache[key] = tmpl;
        return tmpl;
    }

    /// <summary>
    /// Returns a cached Craftsman pitched roof tile spanning seamlessly across a 3-cell-deep cabin
    /// (front/back roof rows at z=2 and z=0 bridging over an empty center attic at z=1):
    ///   - Eave edge at local z = +0.38m (modest 24cm overhang past the 0.14m outer wall face)
    ///   - Ridge peak meeting opposing roof 100% flush at exact local z = -2.00m (2.38m horizontal span, ~33 deg pitch!)
    ///   - Exposed gable ends (trimNegX / trimPosX) pull the rake eave cleanly to +-0.38m (24cm rake overhang)
    ///     and close the triangular attic end completely with a flush solid OuterFacade gable wall at local x = 0.0m!
    /// </summary>
    public SpannedRoofTemplate GetSpannedSlopedRoofTemplate(bool trimNegX, bool trimPosX)
    {
        int key = (trimNegX ? 1 : 0) | (trimPosX ? 2 : 0);
        if (_spannedRoofCache.TryGetValue(key, out var cached))
            return cached;

        float minX = trimNegX ? -0.380f : -1.000f;
        float maxX = trimPosX ? +0.380f : +1.000f;
        float widthX = Mathf.Max(0.40f, maxX - minX);
        float centerX = (minX + maxX) * 0.5f;

        // Slope geometry: local z = +0.38m (front eave) -> local z = -2.00m (center ridge)
        const float zEave = 0.380f;
        const float zRidge = -2.000f;
        const float yEaveBottom = -0.060f;   // Gently overhangs below wall top plate (y=0.0m) along the 24cm eave
        const float yRidgeBottom = 1.460f;   // Natural ~32.6 deg Craftsman gable pitch!
        const float soffitThick = 0.095f;    // Timber rafter deck / soffit (OuterFacade)
        const float shingleThick = 0.068f;   // Dark slate roof shingle plane (RoofShingle)

        float dz = zEave - zRidge;           // 2.380m
        float dy = yRidgeBottom - yEaveBottom; // 1.520m
        float slopeLen = Mathf.Sqrt(dz * dz + dy * dy);
        float pitchRad = Mathf.Atan2(dy, dz); // ~0.568 rad (~32.6 deg)

        // Unit slope-normal pointing upward & forward (+Y, +Z)
        Vector3 slopeNormal = new Vector3(0f, dz / slopeLen, dy / slopeLen);
        Vector3 slopeMidBottom = new Vector3(centerX, (yEaveBottom + yRidgeBottom) * 0.5f, (zEave + zRidge) * 0.5f);
        Basis slopeBasis = Basis.FromEuler(new Vector3(pitchRad, 0f, 0f));

        var arrMesh = new ArrayMesh();
        var hullMesh = new ArrayMesh();

        // Surface 0: OuterFacade (timber underside soffit deck, exposed rafter tails, eaves fascia, solid triangular gable wall)
        var stOuter = new SurfaceTool();
        stOuter.Begin(Mesh.PrimitiveType.Triangles);

        // Timber roof soffit deck (inset 2mm on interior X to prevent seam sparkle)
        Vector3 soffitCenter = slopeMidBottom + slopeNormal * (soffitThick * 0.5f);
        AppendRotatedBox(
            stOuter,
            new Vector3(widthX, soffitThick, slopeLen),
            new Transform3D(slopeBasis, soffitCenter)
        );

        // Carved exposed underside timber rafter tails along the front eave (matching ref_cabin_flush_porch!)
        int rafterCount = widthX >= 1.7f ? 4 : 3;
        for (int r = 0; r < rafterCount; r++)
        {
            float t = (r + 0.5f) / rafterCount;
            float rx = Mathf.Lerp(minX + 0.14f, maxX - 0.14f, t);
            Vector3 rafterPos = new Vector3(rx, yEaveBottom + 0.04f, zEave - 0.19f);
            AppendRotatedBox(
                stOuter,
                new Vector3(0.065f, 0.105f, 0.44f),
                new Transform3D(slopeBasis, rafterPos)
            );
        }

        // Front eaves fascia board tucked cleanly beneath the shingle drip edge
        AppendBeveledBox(
            stOuter,
            new Vector3(widthX, 0.115f, 0.045f),
            0.005f,
            new Vector3(centerX, yEaveBottom + 0.065f, zEave - 0.015f)
        );

        // Exposed gable-end solid triangular clapboard/brick wall closing the attic completely!
        // Placed at local x = 0.0m (exact centerline of the outer gable wall below!) from z = 0.0m -> -1.996m!
        if (trimNegX || trimPosX)
        {
            const float gableHalfT = 0.136f; // 0.272m thick (4mm inset from 0.28m walls below -> zero Z-fight!)
            float yAtWallZ0 = yEaveBottom + dy * (zEave - 0.000f) / dz + 0.03f;
            float yAtRidge = yRidgeBottom + 0.03f;

            // Triangular right-angle gable half-wall vertices in (Y, Z):
            //   p0 = (0, 0.000)       bottom at outer wall corner
            //   p1 = (0, -1.996)      bottom at center ridge
            //   p2 = (yAtRidge, -1.996) peak under center ridge
            //   p3 = (yAtWallZ0, 0.000) eaves knee height at outer wall corner
            Vector3 l0 = new(-gableHalfT, 0.000f,  0.000f);
            Vector3 l1 = new(-gableHalfT, 0.000f, -1.996f);
            Vector3 l2 = new(-gableHalfT, yAtRidge, -1.996f);
            Vector3 l3 = new(-gableHalfT, yAtWallZ0, 0.000f);

            Vector3 r0 = new(+gableHalfT, 0.000f,  0.000f);
            Vector3 r1 = new(+gableHalfT, 0.000f, -1.996f);
            Vector3 r2 = new(+gableHalfT, yAtRidge, -1.996f);
            Vector3 r3 = new(+gableHalfT, yAtWallZ0, 0.000f);

            Vector3 gCenter = new(0f, yAtRidge * 0.35f, -1.0f);

            // Outer & inner gable siding faces (quads since eave knee height yAtWallZ0 > 0)
            AppendQuadOutward(stOuter, l0, l1, l2, l3, gCenter);
            AppendQuadOutward(stOuter, r0, r3, r2, r1, gCenter);
            // Bottom, ridge-butt, sloped-top, and front-corner caps
            AppendQuadOutward(stOuter, l0, r0, r1, l1, gCenter);
            AppendQuadOutward(stOuter, l1, r1, r2, l2, gCenter);
            AppendQuadOutward(stOuter, l3, l2, r2, r3, gCenter);
            AppendQuadOutward(stOuter, l0, l3, r3, r0, gCenter);
        }

        stOuter.Commit(arrMesh);
        stOuter.Commit(hullMesh);

        // Surface 1: RoofShingle (continuous dark charcoal-slate sloped upper plane + subtle course ribs + flush peak ridge cap)
        var stShingle = new SurfaceTool();
        stShingle.Begin(Mesh.PrimitiveType.Triangles);

        Vector3 shingleCenter = slopeMidBottom + slopeNormal * (soffitThick + shingleThick * 0.5f - 0.004f);
        AppendRotatedBox(
            stShingle,
            new Vector3(widthX, shingleThick, slopeLen + 0.03f),
            new Transform3D(slopeBasis, shingleCenter)
        );

        // Molded dark charcoal-slate peak ridge cap meeting the opposite roof seamlessly at z = -2.00m
        AppendBeveledBox(
            stShingle,
            new Vector3(widthX, 0.095f, 0.155f),
            0.012f,
            new Vector3(centerX, yRidgeBottom + soffitThick + shingleThick * 0.55f, zRidge + 0.072f)
        );

        stShingle.Commit(arrMesh);
        stShingle.Commit(hullMesh);

        // Surface 2: FrameMetal (sleek half-round dark anodized metal rain gutter along the front eave!)
        var stMetal = new SurfaceTool();
        stMetal.Begin(Mesh.PrimitiveType.Triangles);
        AppendBeveledBox(
            stMetal,
            new Vector3(widthX, 0.068f, 0.078f),
            0.014f,
            new Vector3(centerX, yEaveBottom + 0.055f, zEave + 0.032f)
        );
        stMetal.Commit(arrMesh);

        Shape3D colShape;
        try
        {
            colShape = hullMesh.CreateConvexShape(clean: true, simplify: true);
        }
        catch
        {
            colShape = new BoxShape3D { Size = new Vector3(widthX, 1.45f, dz) };
        }

        var tmpl = new SpannedRoofTemplate
        {
            MainMesh = arrMesh,
            SurfaceRoles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.RoofShingle, SurfaceSlotRole.FrameMetal],
            CollisionShape = colShape,
            ShapeTransform = Transform3D.Identity
        };

        _spannedRoofCache[key] = tmpl;
        return tmpl;
    }

    /// <summary>
    /// Returns cached unit-scale (Scale = 1.0, Jolt-safe!) material-authentic sub-shard meshes &amp; convex hulls
    /// for Stage 2 (SecondaryShard: half-bricks, short cedar splinters, concrete wedges, bent metal strips, glass chips)
    /// and Stage 3 (MicroCrumb: tiny crumbling brick corners, wood slivers, gravel pebbles, metal/glass flecks).
    /// </summary>
    public FractureChunkTemplate[] GetSubShardTemplates(MaterialSpec mat, DebrisBreakStage stage)
    {
        string family = ResolveFractureMaterialFamily(mat);
        int stageKey = stage == DebrisBreakStage.MicroCrumb ? 3 : 2;
        string cacheKey = $"sub|{family}|s{stageKey}";

        if (_subShardCache.TryGetValue(cacheKey, out var cached))
            return cached;

        const int variantCount = 4;
        var results = new FractureChunkTemplate[variantCount];
        bool isMicro = stageKey == 3;
        var rng = new Random(family.GetHashCode() ^ (stageKey * 7919));

        for (int i = 0; i < variantCount; i++)
        {
            Vector3 size = family switch
            {
                "brick" => isMicro
                    ? new Vector3(0.085f + (float)rng.NextDouble() * 0.045f, 0.055f + (float)rng.NextDouble() * 0.03f, 0.075f + (float)rng.NextDouble() * 0.035f)
                    : new Vector3(0.17f + (float)rng.NextDouble() * 0.08f, 0.085f + (float)rng.NextDouble() * 0.05f, 0.12f + (float)rng.NextDouble() * 0.06f),
                "wood" => isMicro
                    ? new Vector3(0.18f + (float)rng.NextDouble() * 0.10f, 0.035f + (float)rng.NextDouble() * 0.02f, 0.032f + (float)rng.NextDouble() * 0.018f)
                    : new Vector3(0.38f + (float)rng.NextDouble() * 0.16f, 0.065f + (float)rng.NextDouble() * 0.035f, 0.055f + (float)rng.NextDouble() * 0.025f),
                "steel" => isMicro
                    ? new Vector3(0.12f + (float)rng.NextDouble() * 0.06f, 0.08f + (float)rng.NextDouble() * 0.04f, 0.028f)
                    : new Vector3(0.26f + (float)rng.NextDouble() * 0.10f, 0.18f + (float)rng.NextDouble() * 0.07f, 0.042f),
                "glass" => isMicro
                    ? new Vector3(0.10f + (float)rng.NextDouble() * 0.06f, 0.08f + (float)rng.NextDouble() * 0.05f, 0.018f)
                    : new Vector3(0.22f + (float)rng.NextDouble() * 0.09f, 0.16f + (float)rng.NextDouble() * 0.08f, 0.024f),
                _ => isMicro // concrete gravel pebbles / crumbs
                    ? new Vector3(0.095f + (float)rng.NextDouble() * 0.05f, 0.075f + (float)rng.NextDouble() * 0.04f, 0.085f + (float)rng.NextDouble() * 0.045f)
                    : new Vector3(0.22f + (float)rng.NextDouble() * 0.09f, 0.16f + (float)rng.NextDouble() * 0.07f, 0.16f + (float)rng.NextDouble() * 0.07f)
            };

            ArrayMesh mesh = BuildTriangularWedgeShardMesh(
                size,
                upperHalf: (i & 1) == 0,
                addRebar: false,
                rng,
                out ArrayMesh hullMesh,
                out SurfaceSlotRole[] roles
            );

            Shape3D shape;
            try
            {
                shape = hullMesh.CreateConvexShape(clean: true, simplify: true);
                if (shape is ConvexPolygonShape3D convex)
                {
                    convex.Margin = 0.003f;
                }
            }
            catch
            {
                shape = new BoxShape3D { Size = size * 0.8f };
            }

            results[i] = new FractureChunkTemplate
            {
                ChunkMesh = mesh,
                SurfaceRoles = family == "glass" ? [SurfaceSlotRole.GlassPane, SurfaceSlotRole.GlassPane] : roles,
                ChunkShape = shape,
                LocalOffset = Vector3.Zero,
                MassFraction = isMicro ? 0.15f : 0.35f,
                BoundingRadius = Mathf.Max(0.045f, size.Length() * 0.45f)
            };
        }

        _subShardCache[cacheKey] = results;
        return results;
    }

    public IntactPieceTemplate GetIntactTemplate(PieceSpec piece)
    {
        if (_intactCache.TryGetValue(piece.Id, out var cached))
            return cached;

        IntactPieceTemplate? loaded = TryLoadIntactGlb(piece);
        var template = loaded ?? BuildProceduralIntactTemplate(piece);
        _intactCache[piece.Id] = template;
        return template;
    }

    /// <summary>
    /// Resolves texture-driven per-material fracture GLBs FIRST:
    ///   1) res://assets/meshes/fractured/{pieceId}_{materialId}_frac_{a|b}.glb
    ///   2) res://assets/meshes/fractured/{pieceId}_{materialFamily}_frac_{a|b}.glb (for F1 custom cloned materials)
    ///   3) Generic piece fallback res://assets/meshes/fractured/{pieceId}_frac_{a|b}.glb
    ///   4) Procedural material-styled fracture chunks
    /// </summary>
    public FractureChunkTemplate[] GetFractureTemplates(PieceSpec piece, MaterialSpec mat, int variantSeed)
    {
        string[] paths = piece.FractureVariantPaths;
        int variantIdx = paths.Length > 0 ? Math.Abs(variantSeed) % paths.Length : (Math.Abs(variantSeed) & 1);
        char variantLetter = (variantIdx & 1) == 0 ? 'a' : 'b';
        string matId = string.IsNullOrWhiteSpace(mat.Id) ? "concrete" : mat.Id.ToLowerInvariant();
        string matFamily = ResolveFractureMaterialFamily(mat);
        bool includeRebar = ShouldIncludeRebar(mat);
        string cacheKey = $"{piece.Id}|{matId}|v{variantIdx}|r{(includeRebar ? 1 : 0)}|{piece.FractureChunkCount}";

        if (_fractureCache.TryGetValue(cacheKey, out var cached))
            return cached;

        FractureChunkTemplate[]? loaded = null;

        // 1. Exact per-material texture-driven fracture GLB
        string matSpecificPath = $"res://assets/meshes/fractured/{piece.Id}_{matId}_frac_{variantLetter}.glb";
        loaded = TryLoadFractureGlb(matSpecificPath, includeRebar);

        // 2. Cloned F1 custom material inheriting its archetype's texture-driven fracture GLB
        if (loaded == null && !string.Equals(matFamily, matId, StringComparison.OrdinalIgnoreCase))
        {
            string familyPath = $"res://assets/meshes/fractured/{piece.Id}_{matFamily}_frac_{variantLetter}.glb";
            loaded = TryLoadFractureGlb(familyPath, includeRebar);
        }

        // 3. Generic piece fracture GLB fallback
        if (loaded == null)
        {
            string genericPath = paths.Length > 0
                ? paths[variantIdx]
                : $"res://assets/meshes/fractured/{piece.Id}_frac_{variantLetter}.glb";
            if (!string.IsNullOrEmpty(genericPath))
            {
                loaded = TryLoadFractureGlb(genericPath, includeRebar);
            }
        }

        var chunks = loaded ?? BuildProceduralFractureChunks(piece, mat, variantSeed, includeRebar);
        _fractureCache[cacheKey] = chunks;
        return chunks;
    }

    public FractureChunkTemplate[] GetGlassPaneFractureTemplates(int variantSeed)
    {
        const string key = "__glass_pane__";
        if (_fractureCache.TryGetValue(key, out var cached))
            return cached;

        FractureChunkTemplate[]? loaded = TryLoadFractureGlb(GlassPaneFracturePath, includeRebar: false);
        if (loaded != null && loaded.Length > 0)
        {
            _fractureCache[key] = loaded;
            return loaded;
        }

        // Procedural sharp triangular glass daggers centered in the window opening (1.16m x 1.16m x 0.04m at y=1.0m)
        var pseudoPiece = new PieceSpec
        {
            Id = "glass_pane",
            SizeMeters = [1.16f, 1.16f, 0.045f],
            BevelWidth = 0.003f,
            FractureChunkCount = 12,
            GrainStretch = [1.0f, 1.0f, 0.25f]
        };
        var glassMat = new MaterialSpec { Id = "glass", FractureStyle = FractureArchetype.GlassShatter };
        var rawChunks = BuildProceduralFractureChunks(pseudoPiece, glassMat, variantSeed + 17, includeRebar: false);

        var shifted = new FractureChunkTemplate[rawChunks.Length];
        for (int i = 0; i < rawChunks.Length; i++)
        {
            shifted[i] = new FractureChunkTemplate
            {
                ChunkMesh = rawChunks[i].ChunkMesh,
                SurfaceRoles = [SurfaceSlotRole.GlassPane],
                ChunkShape = rawChunks[i].ChunkShape,
                LocalOffset = rawChunks[i].LocalOffset + new Vector3(0f, 0.42f, 0f),
                MassFraction = rawChunks[i].MassFraction,
                BoundingRadius = rawChunks[i].BoundingRadius
            };
        }

        _fractureCache[key] = shifted;
        return shifted;
    }

    // -------------------------------------------------------------------------
    // Multi-Surface GLB Loaders (Blender Forge Wave 4-7 Contract)
    // -------------------------------------------------------------------------

    private static SurfaceSlotRole ClassifySurfaceRole(string? matName, string? nodeName, int surfaceIdx, bool isFractured)
    {
        string m = matName ?? string.Empty;
        string n = nodeName ?? string.Empty;

        if (m.Contains("Rebar", StringComparison.OrdinalIgnoreCase) || n.Contains("Rebar", StringComparison.OrdinalIgnoreCase))
            return SurfaceSlotRole.Rebar;
        if (m.Contains("RoofShingle", StringComparison.OrdinalIgnoreCase) || m.Contains("Shingle", StringComparison.OrdinalIgnoreCase)
            || n.Contains("RoofShingle", StringComparison.OrdinalIgnoreCase))
            return SurfaceSlotRole.RoofShingle;
        if (m.Contains("RoofMembrane", StringComparison.OrdinalIgnoreCase) || m.Contains("Membrane", StringComparison.OrdinalIgnoreCase)
            || m.Contains("RoofGravel", StringComparison.OrdinalIgnoreCase) || n.Contains("RoofMembrane", StringComparison.OrdinalIgnoreCase))
            return SurfaceSlotRole.RoofMembrane;
        if (m.Contains("AsphaltRoad", StringComparison.OrdinalIgnoreCase) || m.Contains("Asphalt", StringComparison.OrdinalIgnoreCase)
            || n.Contains("AsphaltRoad", StringComparison.OrdinalIgnoreCase))
            return SurfaceSlotRole.AsphaltRoad;
        if (m.Contains("FrameMetal", StringComparison.OrdinalIgnoreCase) || m.Contains("Mullion", StringComparison.OrdinalIgnoreCase)
            || n.Contains("FrameMetal", StringComparison.OrdinalIgnoreCase) || n.Contains("Mullion", StringComparison.OrdinalIgnoreCase))
            return SurfaceSlotRole.FrameMetal;
        if (m.Contains("FractureInterior", StringComparison.OrdinalIgnoreCase) || m.Contains("Interior", StringComparison.OrdinalIgnoreCase)
            || m.Contains("CutFace", StringComparison.OrdinalIgnoreCase))
            return SurfaceSlotRole.FractureInterior;
        if (m.Contains("GlassPane", StringComparison.OrdinalIgnoreCase) || m.Contains("Glass", StringComparison.OrdinalIgnoreCase)
            || n.Contains("GlassPane", StringComparison.OrdinalIgnoreCase))
            return SurfaceSlotRole.GlassPane;
        if (m.Contains("OuterFacade", StringComparison.OrdinalIgnoreCase) || m.Contains("Outer", StringComparison.OrdinalIgnoreCase))
            return SurfaceSlotRole.OuterFacade;

        if (isFractured)
        {
            return surfaceIdx switch
            {
                1 => SurfaceSlotRole.FractureInterior,
                2 => SurfaceSlotRole.Rebar,
                _ => SurfaceSlotRole.OuterFacade
            };
        }

        return surfaceIdx == 1 ? SurfaceSlotRole.FrameMetal : SurfaceSlotRole.OuterFacade;
    }

    private sealed class SurfaceBucket
    {
        public readonly List<Vector3> Verts = new(96);
        public readonly List<Vector3> Norms = new(96);
        public readonly List<Vector2> Uvs = new(96);
    }

    private static Node? TryInstantiateGlbRoot(string resPath)
    {
        if (string.IsNullOrWhiteSpace(resPath))
            return null;

        if (ResourceLoader.Exists(resPath))
        {
            var packed = ResourceLoader.Load<PackedScene>(resPath);
            if (packed != null)
            {
                return packed.Instantiate();
            }
        }

        // Runtime fallback for freshly forged Blender .glb files not yet processed by editor .import
        string absPath = ProjectSettings.GlobalizePath(resPath);
        if (!System.IO.File.Exists(absPath))
            return null;

        var doc = new GltfDocument();
        var state = new GltfState();
        if (doc.AppendFromFile(absPath, state) != Error.Ok)
            return null;

        return doc.GenerateScene(state);
    }

    private static IntactPieceTemplate? TryLoadIntactGlb(PieceSpec piece)
    {
        if (string.IsNullOrWhiteSpace(piece.IntactMeshPath))
            return null;

        try
        {
            Node? root = TryInstantiateGlbRoot(piece.IntactMeshPath);
            if (root == null) return null;
            try
            {
                var found = new List<(Mesh Mesh, Transform3D Xform, string NodeName)>();
                CollectAllMeshesRecursive(root, Transform3D.Identity, found);
                if (found.Count == 0) return null;

                var roleBuckets = new Dictionary<SurfaceSlotRole, SurfaceBucket>();
                var glassBucket = new SurfaceBucket();

                foreach (var (mesh, xform, nodeName) in found)
                {
                    int surfCount = mesh.GetSurfaceCount();
                    for (int s = 0; s < surfCount; s++)
                    {
                        string? matName = mesh.SurfaceGetMaterial(s)?.ResourceName;
                        if (string.IsNullOrEmpty(matName)) matName = (mesh as ArrayMesh)?.SurfaceGetName(s);

                        var role = ClassifySurfaceRole(matName, nodeName, s, isFractured: false);
                        if (role == SurfaceSlotRole.GlassPane)
                        {
                            AppendSurfaceToBucket(mesh, s, xform, glassBucket);
                        }
                        else
                        {
                            if (!roleBuckets.TryGetValue(role, out var bucket))
                            {
                                bucket = new SurfaceBucket();
                                roleBuckets[role] = bucket;
                            }
                            AppendSurfaceToBucket(mesh, s, xform, bucket);
                        }
                    }
                }

                if (roleBuckets.Count == 0) return null;

                // Commit multi-surface intact mesh in deterministic role order
                var combinedMain = new ArrayMesh();
                var roleList = new List<SurfaceSlotRole>(roleBuckets.Count);
                SurfaceSlotRole[] orderedRoles =
                [
                    SurfaceSlotRole.OuterFacade,
                    SurfaceSlotRole.FrameMetal,
                    SurfaceSlotRole.AsphaltRoad,
                    SurfaceSlotRole.RoofShingle,
                    SurfaceSlotRole.RoofMembrane,
                    SurfaceSlotRole.FractureInterior,
                    SurfaceSlotRole.Rebar
                ];
                foreach (var role in orderedRoles)
                {
                    if (roleBuckets.TryGetValue(role, out var b) && b.Verts.Count > 0)
                    {
                        CommitBucketSurface(combinedMain, b, Vector3.Zero);
                        roleList.Add(role);
                    }
                }

                if (roleList.Count == 0) return null;

                Shape3D mainShape = BuildBestCollisionShape(piece, combinedMain, out Transform3D shapeXform);
                Mesh? glassMesh = null;
                Transform3D glassXform = Transform3D.Identity;
                Shape3D? glassShape = null;
                Transform3D glassShapeXform = Transform3D.Identity;
                Aabb? glassAabb = null;

                if (glassBucket.Verts.Count > 0)
                {
                    var gm = new ArrayMesh();
                    CommitBucketSurface(gm, glassBucket, Vector3.Zero);
                    glassMesh = gm;
                    var gaabb = gm.GetAabb();
                    glassAabb = gaabb;
                    glassShape = new BoxShape3D
                    {
                        Size = new Vector3(
                            Mathf.Max(0.08f, gaabb.Size.X),
                            Mathf.Max(0.08f, gaabb.Size.Y),
                            Mathf.Max(0.08f, gaabb.Size.Z))
                    };
                    glassShapeXform = new Transform3D(Basis.Identity, gaabb.GetCenter());
                }
                else if (piece.HasGlassPane)
                {
                    bool isCurtain = piece.Id.Equals("curtain_wall", StringComparison.OrdinalIgnoreCase);
                    Vector3 gSize = isCurtain ? new Vector3(1.90f, 1.66f, 0.04f) : new Vector3(1.16f, 1.16f, 0.05f);
                    Vector3 gCenter = isCurtain ? new Vector3(0f, 1.13f, 0f) : new Vector3(0f, 1.0f, 0f);
                    glassMesh = BuildBeveledBoxMesh(gSize, 0.004f, gCenter);
                    glassAabb = glassMesh.GetAabb();
                    glassShape = new BoxShape3D { Size = new Vector3(gSize.X, gSize.Y, 0.08f) };
                    glassShapeXform = new Transform3D(Basis.Identity, gCenter);
                }

                return new IntactPieceTemplate
                {
                    MainMesh = combinedMain,
                    MainSurfaceRoles = roleList.ToArray(),
                    MainTransform = Transform3D.Identity,
                    CollisionShape = mainShape,
                    ShapeTransform = shapeXform,
                    GlassPaneMesh = glassMesh,
                    GlassTransform = glassXform,
                    GlassCollisionShape = glassShape,
                    GlassShapeTransform = glassShapeXform,
                    GlassAabb = glassAabb
                };
            }
            finally
            {
                root.Free();
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[StructuralMeshFactory] Falling back to procedural intact mesh for '{piece.Id}': {ex.Message}");
            return null;
        }
    }

    private static FractureChunkTemplate[]? TryLoadFractureGlb(string resPath, bool includeRebar)
    {
        if (string.IsNullOrWhiteSpace(resPath))
            return null;

        try
        {
            Node? root = TryInstantiateGlbRoot(resPath);
            if (root == null) return null;
            try
            {
                // Collect each fractured chunk node (grouping any child rebar/submesh under its parent chunk)
                var chunkGroups = new List<List<(Mesh Mesh, Transform3D Xform, string NodeName)>>();
                CollectFractureChunkGroups(root, Transform3D.Identity, chunkGroups);

                if (chunkGroups.Count == 0) return null;

                var builtChunks = new List<(ArrayMesh Mesh, SurfaceSlotRole[] Roles, Shape3D Shape, Vector3 Centroid, float Vol, float Radius)>(chunkGroups.Count);
                float totalVol = 0f;

                foreach (var group in chunkGroups)
                {
                    var roleBuckets = new Dictionary<SurfaceSlotRole, SurfaceBucket>();
                    foreach (var (mesh, xform, nodeName) in group)
                    {
                        int surfCount = mesh.GetSurfaceCount();
                        for (int s = 0; s < surfCount; s++)
                        {
                            string? matName = mesh.SurfaceGetMaterial(s)?.ResourceName;
                            if (string.IsNullOrEmpty(matName)) matName = (mesh as ArrayMesh)?.SurfaceGetName(s);
                            var role = ClassifySurfaceRole(matName, nodeName, s, isFractured: true);

                            if (role == SurfaceSlotRole.Rebar && !includeRebar)
                                continue;

                            if (!roleBuckets.TryGetValue(role, out var bucket))
                            {
                                bucket = new SurfaceBucket();
                                roleBuckets[role] = bucket;
                            }
                            AppendSurfaceToBucket(mesh, s, xform, bucket);
                        }
                    }

                    // Compute AABB centroid, volume, and physics hull strictly from non-Rebar structural surfaces!
                    Vector3 minV = new(float.MaxValue, float.MaxValue, float.MaxValue);
                    Vector3 maxV = new(float.MinValue, float.MinValue, float.MinValue);
                    int structuralVertCount = 0;

                    foreach (var kv in roleBuckets)
                    {
                        if (kv.Key == SurfaceSlotRole.Rebar) continue;
                        var verts = kv.Value.Verts;
                        for (int i = 0; i < verts.Count; i++)
                        {
                            minV = minV.Min(verts[i]);
                            maxV = maxV.Max(verts[i]);
                            structuralVertCount++;
                        }
                    }

                    if (structuralVertCount == 0) continue;

                    Vector3 centroid = (minV + maxV) * 0.5f;
                    Vector3 span = maxV - minV;
                    float vol = Mathf.Max(0.002f, span.X * span.Y * span.Z);
                    float radius = Mathf.Max(0.08f, span.Length() * 0.5f);
                    totalVol += vol;

                    // Build recentered multi-surface visual ArrayMesh (OuterFacade=0, FractureInterior=1, Rebar=2, ...)
                    var visualMesh = new ArrayMesh();
                    var roles = new List<SurfaceSlotRole>(roleBuckets.Count);
                    SurfaceSlotRole[] orderedRoles =
                    [
                        SurfaceSlotRole.OuterFacade,
                        SurfaceSlotRole.FractureInterior,
                        SurfaceSlotRole.Rebar,
                        SurfaceSlotRole.FrameMetal,
                        SurfaceSlotRole.AsphaltRoad,
                        SurfaceSlotRole.RoofShingle,
                        SurfaceSlotRole.RoofMembrane,
                        SurfaceSlotRole.GlassPane
                    ];

                    // Build structural-only mesh (excluding Rebar) strictly for compact Jolt ConvexPolygonShape3D
                    var hullMesh = new ArrayMesh();
                    foreach (var role in orderedRoles)
                    {
                        if (!roleBuckets.TryGetValue(role, out var bucket) || bucket.Verts.Count == 0) continue;
                        CommitBucketSurface(visualMesh, bucket, centroid);
                        roles.Add(role);

                        if (role != SurfaceSlotRole.Rebar)
                        {
                            CommitBucketSurface(hullMesh, bucket, centroid);
                        }
                    }

                    if (roles.Count == 0) continue;

                    Shape3D shape;
                    try
                    {
                        shape = hullMesh.CreateConvexShape(clean: true, simplify: true);
                        if (shape is ConvexPolygonShape3D convex)
                        {
                            convex.Margin = 0.004f;
                        }
                    }
                    catch
                    {
                        shape = new BoxShape3D
                        {
                            Size = new Vector3(
                                Mathf.Max(0.06f, span.X),
                                Mathf.Max(0.06f, span.Y),
                                Mathf.Max(0.06f, span.Z))
                        };
                    }

                    builtChunks.Add((visualMesh, roles.ToArray(), shape, centroid, vol, radius));
                }

                if (builtChunks.Count == 0) return null;

                var result = new FractureChunkTemplate[builtChunks.Count];
                for (int i = 0; i < builtChunks.Count; i++)
                {
                    var c = builtChunks[i];
                    result[i] = new FractureChunkTemplate
                    {
                        ChunkMesh = c.Mesh,
                        SurfaceRoles = c.Roles,
                        ChunkShape = c.Shape,
                        LocalOffset = c.Centroid,
                        MassFraction = totalVol > 0.0001f ? c.Vol / totalVol : 1f / builtChunks.Count,
                        BoundingRadius = c.Radius
                    };
                }
                return result;
            }
            finally
            {
                root.Free();
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[StructuralMeshFactory] Falling back to procedural fracture chunks for '{resPath}': {ex.Message}");
            return null;
        }
    }

    private static void CollectAllMeshesRecursive(
        Node node,
        Transform3D parentXform,
        List<(Mesh Mesh, Transform3D Xform, string NodeName)> outMeshes)
    {
        Transform3D curXform = node is Node3D n3 ? parentXform * n3.Transform : parentXform;
        if (node is MeshInstance3D mi && mi.Mesh != null)
        {
            outMeshes.Add((mi.Mesh, curXform, node.Name.ToString()));
        }

        int childCount = node.GetChildCount();
        for (int i = 0; i < childCount; i++)
        {
            CollectAllMeshesRecursive(node.GetChild(i), curXform, outMeshes);
        }
    }

    private static void CollectFractureChunkGroups(
        Node node,
        Transform3D parentXform,
        List<List<(Mesh Mesh, Transform3D Xform, string NodeName)>> outGroups)
    {
        Transform3D curXform = node is Node3D n3 ? parentXform * n3.Transform : parentXform;

        if (node is MeshInstance3D mi && mi.Mesh != null)
        {
            // This MeshInstance3D represents a fracture chunk (collect any child rebar/submeshes with it)
            var group = new List<(Mesh, Transform3D, string)>(2)
            {
                (mi.Mesh, curXform, node.Name.ToString())
            };
            int subCount = node.GetChildCount();
            for (int i = 0; i < subCount; i++)
            {
                CollectAllMeshesRecursive(node.GetChild(i), curXform, group);
            }
            outGroups.Add(group);
            return;
        }

        int childCount = node.GetChildCount();
        for (int i = 0; i < childCount; i++)
        {
            CollectFractureChunkGroups(node.GetChild(i), curXform, outGroups);
        }
    }

    private static void AppendSurfaceToBucket(Mesh src, int surfaceIdx, Transform3D xform, SurfaceBucket bucket)
    {
        var arrays = src.SurfaceGetArrays(surfaceIdx);
        if (arrays.Count <= (int)Mesh.ArrayType.Vertex || arrays[(int)Mesh.ArrayType.Vertex].VariantType == Variant.Type.Nil)
            return;

        var vArr = (Vector3[])arrays[(int)Mesh.ArrayType.Vertex];
        var nArr = arrays[(int)Mesh.ArrayType.Normal].VariantType != Variant.Type.Nil
            ? (Vector3[])arrays[(int)Mesh.ArrayType.Normal]
            : null;
        var uvArr = arrays[(int)Mesh.ArrayType.TexUV].VariantType != Variant.Type.Nil
            ? (Vector2[])arrays[(int)Mesh.ArrayType.TexUV]
            : null;
        var idxArr = arrays[(int)Mesh.ArrayType.Index].VariantType != Variant.Type.Nil
            ? (int[])arrays[(int)Mesh.ArrayType.Index]
            : null;

        Basis normalBasis = xform.Basis.Inverse().Transposed();
        int count = idxArr != null ? idxArr.Length : vArr.Length;
        for (int k = 0; k < count; k++)
        {
            int vi = idxArr != null ? idxArr[k] : k;
            bucket.Verts.Add(xform * vArr[vi]);
            Vector3 nrm = nArr != null && vi < nArr.Length ? (normalBasis * nArr[vi]).Normalized() : Vector3.Up;
            bucket.Norms.Add(nrm.LengthSquared() > 0.001f ? nrm : Vector3.Up);
            bucket.Uvs.Add(uvArr != null && vi < uvArr.Length ? uvArr[vi] : Vector2.Zero);
        }
    }

    private static void CommitBucketSurface(ArrayMesh dst, SurfaceBucket bucket, Vector3 offsetToSubtract)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        int count = bucket.Verts.Count;
        for (int i = 0; i < count; i++)
        {
            st.SetNormal(bucket.Norms[i]);
            st.SetUV(bucket.Uvs[i]);
            st.AddVertex(bucket.Verts[i] - offsetToSubtract);
        }
        st.Commit(dst);
    }

    private static Shape3D BuildBestCollisionShape(PieceSpec piece, Mesh mainMesh, out Transform3D shapeXform)
    {
        if (piece.Id is "sloped_roof" or "stairs" or "rooftop_hvac")
        {
            try
            {
                shapeXform = Transform3D.Identity;
                return mainMesh.CreateConvexShape(clean: true, simplify: true);
            }
            catch
            {
                // Fall back to AABB box shape
            }
        }

        var aabb = mainMesh.GetAabb();
        Vector3 size = new(
            Mathf.Max(0.12f, aabb.Size.X),
            Mathf.Max(0.12f, aabb.Size.Y),
            Mathf.Max(0.12f, aabb.Size.Z)
        );
        shapeXform = new Transform3D(Basis.Identity, aabb.GetCenter());
        return new BoxShape3D { Size = size };
    }

    // -------------------------------------------------------------------------
    // Procedural Architectural Fallbacks for All 13 Wave 6 Pieces
    // -------------------------------------------------------------------------

    private static IntactPieceTemplate BuildProceduralIntactTemplate(PieceSpec piece)
    {
        float sx = piece.SizeMeters.Length > 0 ? piece.SizeMeters[0] : 2.0f;
        float sy = piece.SizeMeters.Length > 1 ? piece.SizeMeters[1] : 2.0f;
        float sz = piece.SizeMeters.Length > 2 ? piece.SizeMeters[2] : 0.28f;
        float bevel = Mathf.Clamp(piece.BevelWidth, 0.008f, 0.03f);

        Mesh mainMesh;
        SurfaceSlotRole[] mainRoles = [SurfaceSlotRole.OuterFacade];
        Shape3D mainShape;
        Transform3D shapeXform;
        Mesh? glassMesh = null;
        Shape3D? glassShape = null;
        Transform3D glassShapeXform = Transform3D.Identity;
        Aabb? glassAabb = null;

        switch (piece.Id)
        {
            case "window_wall":
            {
                var arrMesh = new ArrayMesh();

                var stOuter = new SurfaceTool();
                stOuter.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stOuter, new Vector3(sx, 0.44f, sz), bevel, new Vector3(0f, 0.22f, 0f));
                AppendBeveledBox(stOuter, new Vector3(sx, 0.36f, sz), bevel, new Vector3(0f, sy - 0.18f, 0f));
                float sideW = (sx - 1.24f) * 0.5f;
                AppendBeveledBox(stOuter, new Vector3(sideW, 1.20f, sz), bevel, new Vector3(-(1.24f + sideW) * 0.5f, 1.04f, 0f));
                AppendBeveledBox(stOuter, new Vector3(sideW, 1.20f, sz), bevel, new Vector3((1.24f + sideW) * 0.5f, 1.04f, 0f));
                AppendBeveledBox(stOuter, new Vector3(1.36f, 0.06f, sz + 0.07f), 0.008f, new Vector3(0f, 0.44f, 0f));
                AppendBeveledBox(stOuter, new Vector3(1.36f, 0.06f, sz + 0.06f), 0.008f, new Vector3(0f, sy - 0.36f, 0f));
                stOuter.Commit(arrMesh);

                // Slim 0.04m anodized mullions
                var stMetal = new SurfaceTool();
                stMetal.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stMetal, new Vector3(1.24f, 0.042f, 0.11f), 0.005f, new Vector3(0f, 0.46f, 0f));
                AppendBeveledBox(stMetal, new Vector3(1.24f, 0.042f, 0.11f), 0.005f, new Vector3(0f, 1.62f, 0f));
                AppendBeveledBox(stMetal, new Vector3(0.042f, 1.20f, 0.11f), 0.005f, new Vector3(-0.60f, 1.04f, 0f));
                AppendBeveledBox(stMetal, new Vector3(0.042f, 1.20f, 0.11f), 0.005f, new Vector3(0.60f, 1.04f, 0f));
                AppendBeveledBox(stMetal, new Vector3(0.032f, 1.16f, 0.07f), 0.004f, new Vector3(0f, 1.04f, 0f));
                AppendBeveledBox(stMetal, new Vector3(1.20f, 0.032f, 0.07f), 0.004f, new Vector3(0f, 1.08f, 0f));
                stMetal.Commit(arrMesh);

                mainMesh = arrMesh;
                mainRoles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FrameMetal];
                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));

                glassMesh = BuildBeveledBoxMesh(new Vector3(1.20f, 1.16f, 0.035f), 0.003f, new Vector3(0f, 1.04f, 0f));
                glassAabb = glassMesh.GetAabb();
                glassShape = new BoxShape3D { Size = new Vector3(1.20f, 1.16f, 0.08f) };
                glassShapeXform = new Transform3D(Basis.Identity, new Vector3(0f, 1.04f, 0f));
                break;
            }

            case "curtain_wall":
            {
                var arrMesh = new ArrayMesh();

                // Surface 0: 0.26m floor-edge spandrel band
                var stOuter = new SurfaceTool();
                stOuter.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stOuter, new Vector3(sx, 0.26f, sz), 0.01f, new Vector3(0f, 0.13f, 0f));
                stOuter.Commit(arrMesh);

                // Surface 1: razor-slim 0.045m dark-anodized vertical & transom mullions
                var stMetal = new SurfaceTool();
                stMetal.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stMetal, new Vector3(sx, 0.045f, sz * 0.85f), 0.005f, new Vector3(0f, 0.28f, 0f));
                AppendBeveledBox(stMetal, new Vector3(sx, 0.045f, sz * 0.85f), 0.005f, new Vector3(0f, sy - 0.022f, 0f));
                AppendBeveledBox(stMetal, new Vector3(sx, 0.038f, sz * 0.65f), 0.004f, new Vector3(0f, 1.24f, 0f));
                AppendBeveledBox(stMetal, new Vector3(0.045f, sy - 0.26f, sz * 0.85f), 0.005f, new Vector3(-sx * 0.5f + 0.022f, 1.13f, 0f));
                AppendBeveledBox(stMetal, new Vector3(0.045f, sy - 0.26f, sz * 0.85f), 0.005f, new Vector3(sx * 0.5f - 0.022f, 1.13f, 0f));
                AppendBeveledBox(stMetal, new Vector3(0.040f, sy - 0.26f, sz * 0.72f), 0.004f, new Vector3(0f, 1.13f, 0f));
                stMetal.Commit(arrMesh);

                mainMesh = arrMesh;
                mainRoles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FrameMetal];
                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));

                glassMesh = BuildBeveledBoxMesh(new Vector3(sx - 0.08f, sy - 0.32f, 0.035f), 0.003f, new Vector3(0f, 1.13f, 0f));
                glassAabb = glassMesh.GetAabb();
                glassShape = new BoxShape3D { Size = new Vector3(sx - 0.08f, sy - 0.32f, 0.08f) };
                glassShapeXform = new Transform3D(Basis.Identity, new Vector3(0f, 1.13f, 0f));
                break;
            }

            case "door_wall":
            {
                var arrMesh = new ArrayMesh();

                // Surface 0: masonry/concrete jambs + header + projecting awning lintel
                var stOuter = new SurfaceTool();
                stOuter.Begin(Mesh.PrimitiveType.Triangles);
                float doorW = 1.12f;
                float sideW = (sx - doorW) * 0.5f;
                AppendBeveledBox(stOuter, new Vector3(sideW, sy, sz), bevel, new Vector3(-(doorW + sideW) * 0.5f, sy * 0.5f, 0f));
                AppendBeveledBox(stOuter, new Vector3(sideW, sy, sz), bevel, new Vector3((doorW + sideW) * 0.5f, sy * 0.5f, 0f));
                AppendBeveledBox(stOuter, new Vector3(doorW, 0.14f, sz), bevel, new Vector3(0f, sy - 0.07f, 0f));
                // Projecting awning canopy above doorway
                AppendBeveledBox(stOuter, new Vector3(doorW + 0.32f, 0.07f, sz + 0.34f), 0.008f, new Vector3(0f, 1.56f, 0.14f));
                stOuter.Commit(arrMesh);

                // Surface 1: recessed metal frame + paneled door leaf
                var stMetal = new SurfaceTool();
                stMetal.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stMetal, new Vector3(doorW, 1.50f, 0.08f), 0.008f, new Vector3(0f, 0.77f, -0.02f));
                AppendBeveledBox(stMetal, new Vector3(doorW + 0.04f, 0.05f, 0.14f), 0.005f, new Vector3(0f, 1.54f, 0f));
                AppendBeveledBox(stMetal, new Vector3(doorW + 0.04f, 0.05f, 0.14f), 0.005f, new Vector3(0f, 1.88f, 0f));
                stMetal.Commit(arrMesh);

                mainMesh = arrMesh;
                mainRoles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FrameMetal];
                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));

                // Separate shatterable glazed upper transom
                glassMesh = BuildBeveledBoxMesh(new Vector3(doorW - 0.08f, 0.28f, 0.035f), 0.003f, new Vector3(0f, 1.71f, 0f));
                glassAabb = glassMesh.GetAabb();
                glassShape = new BoxShape3D { Size = new Vector3(doorW - 0.08f, 0.28f, 0.08f) };
                glassShapeXform = new Transform3D(Basis.Identity, new Vector3(0f, 1.71f, 0f));
                break;
            }

            case "road_deck":
            {
                var arrMesh = new ArrayMesh();

                // Surface 0: structural concrete slab + raised sidewalk curbs
                var stOuter = new SurfaceTool();
                stOuter.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stOuter, new Vector3(sx, 0.24f, sz), bevel, new Vector3(0f, 0.12f, 0f));
                AppendBeveledBox(stOuter, new Vector3(sx, 0.14f, 0.22f), 0.01f, new Vector3(0f, 0.28f, -sz * 0.5f + 0.11f));
                AppendBeveledBox(stOuter, new Vector3(sx, 0.14f, 0.22f), 0.01f, new Vector3(0f, 0.28f, sz * 0.5f - 0.11f));
                stOuter.Commit(arrMesh);

                // Surface 1: sleek tubular galvanized steel crash-guardrails along curbs
                var stMetal = new SurfaceTool();
                stMetal.Begin(Mesh.PrimitiveType.Triangles);
                float railZ = sz * 0.5f - 0.07f;
                for (int side = -1; side <= 1; side += 2)
                {
                    float zPos = side * railZ;
                    AppendBeveledBox(stMetal, new Vector3(sx, 0.06f, 0.05f), 0.005f, new Vector3(0f, 0.68f, zPos));
                    AppendBeveledBox(stMetal, new Vector3(sx, 0.045f, 0.04f), 0.004f, new Vector3(0f, 0.48f, zPos));
                    AppendBeveledBox(stMetal, new Vector3(0.05f, 0.42f, 0.05f), 0.004f, new Vector3(-0.72f, 0.52f, zPos));
                    AppendBeveledBox(stMetal, new Vector3(0.05f, 0.42f, 0.05f), 0.004f, new Vector3(0.72f, 0.52f, zPos));
                }
                stMetal.Commit(arrMesh);

                // Surface 2: weathered dark asphalt roadway top surface
                var stAsphalt = new SurfaceTool();
                stAsphalt.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stAsphalt, new Vector3(sx, 0.06f, sz - 0.42f), 0.006f, new Vector3(0f, 0.25f, 0f));
                stAsphalt.Commit(arrMesh);

                mainMesh = arrMesh;
                mainRoles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FrameMetal, SurfaceSlotRole.AsphaltRoad];
                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));
                break;
            }

            case "truss_span":
            {
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                float chord = 0.14f;
                // Top and bottom box chords
                AppendBeveledBox(st, new Vector3(sx, chord, sz), 0.008f, new Vector3(0f, chord * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(sx, chord, sz), 0.008f, new Vector3(0f, sy - chord * 0.5f, 0f));
                // End & center vertical posts
                AppendBeveledBox(st, new Vector3(0.11f, sy, sz * 0.85f), 0.006f, new Vector3(-sx * 0.5f + 0.055f, sy * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(0.11f, sy, sz * 0.85f), 0.006f, new Vector3(sx * 0.5f - 0.055f, sy * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(0.09f, sy, sz * 0.72f), 0.005f, new Vector3(0f, sy * 0.5f, 0f));
                // Slender X-laced Warren lattice diagonal web members
                AppendRotatedBox(
                    st,
                    new Vector3(2.45f, 0.10f, sz * 0.58f),
                    new Transform3D(Basis.FromEuler(new Vector3(0f, 0f, Mathf.Pi * 0.25f)), new Vector3(0f, sy * 0.5f, 0f))
                );
                AppendRotatedBox(
                    st,
                    new Vector3(2.45f, 0.10f, sz * 0.58f),
                    new Transform3D(Basis.FromEuler(new Vector3(0f, 0f, -Mathf.Pi * 0.25f)), new Vector3(0f, sy * 0.5f, 0f))
                );
                mainMesh = st.Commit();
                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));
                break;
            }

            case "rooftop_hvac":
            {
                var arrMesh = new ArrayMesh();

                // Surface 0: twin louvered HVAC chiller cabinets on equipment curb
                var stOuter = new SurfaceTool();
                stOuter.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stOuter, new Vector3(1.70f, 0.14f, 1.65f), 0.01f, new Vector3(0f, 0.07f, 0f));
                AppendBeveledBox(stOuter, new Vector3(0.74f, 0.82f, 1.38f), 0.014f, new Vector3(-0.42f, 0.55f, 0f));
                AppendBeveledBox(stOuter, new Vector3(0.74f, 0.72f, 1.15f), 0.014f, new Vector3(0.42f, 0.50f, -0.08f));
                stOuter.Commit(arrMesh);

                // Surface 1: exhaust fan shrouds, duct elbow, vent stack, and slim radio mast
                var stMetal = new SurfaceTool();
                stMetal.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(stMetal, new Vector3(0.52f, 0.16f, 0.52f), 0.01f, new Vector3(-0.42f, 1.02f, -0.30f));
                AppendBeveledBox(stMetal, new Vector3(0.52f, 0.16f, 0.52f), 0.01f, new Vector3(-0.42f, 1.02f, 0.30f));
                AppendBeveledBox(stMetal, new Vector3(0.28f, 0.24f, 0.75f), 0.008f, new Vector3(0.42f, 0.96f, 0.20f));
                AppendBeveledBox(stMetal, new Vector3(0.05f, 1.30f, 0.05f), 0.004f, new Vector3(0.68f, 0.72f, -0.58f));
                stMetal.Commit(arrMesh);

                mainMesh = arrMesh;
                mainRoles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FrameMetal];
                mainShape = mainMesh.CreateConvexShape(clean: true, simplify: true);
                shapeXform = Transform3D.Identity;
                break;
            }

            case "pillar":
            {
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(st, new Vector3(sx * 1.24f, 0.14f, sz * 1.24f), bevel, new Vector3(0f, 0.07f, 0f));
                AppendBeveledBox(st, new Vector3(sx, sy - 0.28f, sz), bevel, new Vector3(0f, sy * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(sx * 1.24f, 0.14f, sz * 1.24f), bevel, new Vector3(0f, sy - 0.07f, 0f));
                mainMesh = st.Commit();

                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));
                break;
            }

            case "beam":
            {
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                float flangeH = sy * 0.22f;
                float webH = sy - 2f * flangeH;
                AppendBeveledBox(st, new Vector3(sx, flangeH, sz), bevel * 0.6f, new Vector3(0f, flangeH * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(sx, webH, sz * 0.30f), bevel * 0.4f, new Vector3(0f, sy * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(sx, flangeH, sz), bevel * 0.6f, new Vector3(0f, sy - flangeH * 0.5f, 0f));
                mainMesh = st.Commit();

                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));
                break;
            }

            case "sloped_roof":
            {
                // Thin-profile (~0.18m) pitched architectural roof shell (~32 deg) — NO solid pyramid wedge!
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                float pitchRad = Mathf.Atan2(1.28f, 2.08f);
                float slopeLen = Mathf.Sqrt(1.28f * 1.28f + 2.08f * 2.08f);
                AppendRotatedBox(
                    st,
                    new Vector3(sx, 0.18f, slopeLen),
                    new Transform3D(Basis.FromEuler(new Vector3(pitchRad, 0f, 0f)), new Vector3(0f, 0.64f, 0.04f))
                );
                // Ridge cap along peak (-Z)
                AppendBeveledBox(st, new Vector3(sx, 0.10f, 0.16f), 0.008f, new Vector3(0f, 1.30f, -0.98f));
                mainMesh = st.Commit();
                mainShape = mainMesh.CreateConvexShape(clean: true, simplify: true);
                shapeXform = Transform3D.Identity;
                break;
            }

            case "stairs":
            {
                const int steps = 8;
                var arrMesh = new ArrayMesh();
                var stOuter = new SurfaceTool();
                stOuter.Begin(Mesh.PrimitiveType.Triangles);
                float stepD = sz / steps;
                float stepH = sy / steps;
                for (int i = 0; i < steps; i++)
                {
                    float h = (i + 1) * stepH;
                    float zCenter = -sz * 0.5f + (i + 0.5f) * stepD;
                    AppendBeveledBox(stOuter, new Vector3(sx, h, stepD), bevel * 0.5f, new Vector3(0f, h * 0.5f, zCenter));
                }
                stOuter.Commit(arrMesh);

                // Slim FrameMetal side handrails
                var stMetal = new SurfaceTool();
                stMetal.Begin(Mesh.PrimitiveType.Triangles);
                float stairPitch = Mathf.Atan2(sy, sz);
                float railLen = Mathf.Sqrt(sy * sy + sz * sz);
                for (int side = -1; side <= 1; side += 2)
                {
                    float rx = side * (sx * 0.5f - 0.05f);
                    AppendRotatedBox(
                        stMetal,
                        new Vector3(0.045f, 0.045f, railLen),
                        new Transform3D(Basis.FromEuler(new Vector3(-stairPitch, 0f, 0f)), new Vector3(rx, sy * 0.5f + 0.78f, 0f))
                    );
                }
                stMetal.Commit(arrMesh);

                mainMesh = arrMesh;
                mainRoles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FrameMetal];
                mainShape = mainMesh.CreateConvexShape(clean: true, simplify: true);
                shapeXform = Transform3D.Identity;
                break;
            }

            case "support_brace":
            {
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(st, new Vector3(sx, 0.20f, sz), bevel * 0.7f, new Vector3(0f, sy - 0.10f, 0f));
                AppendBeveledBox(st, new Vector3(0.20f, sy, sz), bevel * 0.7f, new Vector3(-sx * 0.5f + 0.10f, sy * 0.5f, 0f));
                AppendRotatedBox(
                    st,
                    new Vector3(sx * 1.18f, 0.18f, sz * 0.85f),
                    new Transform3D(Basis.FromEuler(new Vector3(0f, 0f, Mathf.Pi * 0.25f)), new Vector3(0f, sy * 0.5f, 0f))
                );
                mainMesh = st.Commit();
                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));
                break;
            }

            default:
            {
                mainMesh = BuildBeveledBoxMesh(new Vector3(sx, sy, sz), bevel, new Vector3(0f, sy * 0.5f, 0f));
                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));
                break;
            }
        }

        return new IntactPieceTemplate
        {
            MainMesh = mainMesh,
            MainSurfaceRoles = mainRoles,
            MainTransform = Transform3D.Identity,
            CollisionShape = mainShape,
            ShapeTransform = shapeXform,
            GlassPaneMesh = glassMesh,
            GlassTransform = Transform3D.Identity,
            GlassCollisionShape = glassShape,
            GlassShapeTransform = glassShapeXform,
            GlassAabb = glassAabb
        };
    }

    // -------------------------------------------------------------------------
    // Procedural Sharp Triangular Wedge Fallback Fracture Generator (+ Rebar)
    // -------------------------------------------------------------------------

    private static FractureChunkTemplate[] BuildProceduralFractureChunks(PieceSpec piece, MaterialSpec mat, int seed, bool includeRebar)
    {
        float sx = piece.SizeMeters.Length > 0 ? piece.SizeMeters[0] : 2.0f;
        float sy = piece.SizeMeters.Length > 1 ? piece.SizeMeters[1] : 2.0f;
        float sz = piece.SizeMeters.Length > 2 ? piece.SizeMeters[2] : 0.28f;

        var rng = new Random(seed * 48611 ^ piece.Id.GetHashCode() ^ (int)mat.FractureStyle * 919);

        int nx = sx >= 1.2f ? 2 : 1;
        int ny = sy >= 1.2f ? 2 : 1;
        int nz = sz >= 1.2f ? 2 : 1;
        if (mat.FractureStyle == FractureArchetype.GlassShatter) { nx = 3; ny = 2; nz = 1; }

        float[] cutsX = BuildJitteredCuts(-sx * 0.5f, sx * 0.5f, nx, rng);
        float[] cutsY = BuildJitteredCuts(0f, sy, ny, rng);
        float[] cutsZ = BuildJitteredCuts(-sz * 0.5f, sz * 0.5f, nz, rng);

        bool pieceHasRebar = includeRebar && piece.Id is "wall" or "window_wall" or "door_wall" or "pillar" or "floor_slab" or "road_deck";
        var chunks = new List<FractureChunkTemplate>(nx * ny * nz * 2);
        var rawCells = new List<(Vector3 Center, Vector3 Size, float Vol, bool UpperHalf)>(nx * ny * nz * 2);
        float totalVol = 0f;

        for (int ix = 0; ix < nx; ix++)
        {
            for (int iy = 0; iy < ny; iy++)
            {
                for (int iz = 0; iz < nz; iz++)
                {
                    float minX = cutsX[ix] + JoltShrinkMargin;
                    float maxX = cutsX[ix + 1] - JoltShrinkMargin;
                    float minY = cutsY[iy] + JoltShrinkMargin;
                    float maxY = cutsY[iy + 1] - JoltShrinkMargin;
                    float minZ = cutsZ[iz] + JoltShrinkMargin;
                    float maxZ = cutsZ[iz + 1] - JoltShrinkMargin;

                    float w = Mathf.Max(0.06f, maxX - minX);
                    float h = Mathf.Max(0.06f, maxY - minY);
                    float d = Mathf.Max(0.05f, maxZ - minZ);
                    Vector3 center = new((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, (minZ + maxZ) * 0.5f);
                    float vol = w * h * d * 0.5f;

                    // Split each cell diagonally into 2 sharp triangular prism wedges!
                    totalVol += vol * 2f;
                    rawCells.Add((center + new Vector3(-w * 0.14f, -h * 0.14f, 0f), new Vector3(w, h, d), vol, false));
                    rawCells.Add((center + new Vector3(w * 0.14f, h * 0.14f, 0f), new Vector3(w, h, d), vol, true));
                }
            }
        }

        foreach (var (center, size, vol, upperHalf) in rawCells)
        {
            var chunkMesh = BuildTriangularWedgeShardMesh(size, upperHalf, pieceHasRebar, rng, out ArrayMesh hullMesh, out SurfaceSlotRole[] roles);
            Shape3D chunkShape;
            try
            {
                chunkShape = hullMesh.CreateConvexShape(clean: true, simplify: true);
            }
            catch
            {
                chunkShape = new BoxShape3D { Size = size * 0.75f };
            }

            chunks.Add(new FractureChunkTemplate
            {
                ChunkMesh = chunkMesh,
                SurfaceRoles = roles,
                ChunkShape = chunkShape,
                LocalOffset = center,
                MassFraction = totalVol > 0.0001f ? vol / totalVol : 1f / rawCells.Count,
                BoundingRadius = size.Length() * 0.45f
            });
        }

        return chunks.ToArray();
    }

    private static ArrayMesh BuildTriangularWedgeShardMesh(
        Vector3 size,
        bool upperHalf,
        bool addRebar,
        Random rng,
        out ArrayMesh hullMesh,
        out SurfaceSlotRole[] roles)
    {
        Vector3 h = size * 0.5f;
        float jx = ((float)rng.NextDouble() - 0.5f) * size.X * 0.16f;
        float jy = ((float)rng.NextDouble() - 0.5f) * size.Y * 0.16f;

        // Sharp diagonal triangular prism vertices centered around origin
        Vector3 p0, p1, p2;
        if (!upperHalf)
        {
            p0 = new(-h.X, -h.Y, 0f);
            p1 = new(h.X + jx * 0.3f, -h.Y, 0f);
            p2 = new(-h.X, h.Y + jy * 0.3f, 0f);
        }
        else
        {
            p0 = new(h.X, h.Y, 0f);
            p1 = new(-h.X + jx * 0.3f, h.Y, 0f);
            p2 = new(h.X, -h.Y + jy * 0.3f, 0f);
        }

        Vector3 centroid = (p0 + p1 + p2) * (1f / 3f);
        p0 -= centroid;
        p1 -= centroid;
        p2 -= centroid;

        Vector3 f0 = p0 + new Vector3(0f, 0f, h.Z);
        Vector3 f1 = p1 + new Vector3(0f, 0f, h.Z);
        Vector3 f2 = p2 + new Vector3(0f, 0f, h.Z);
        Vector3 b0 = p0 - new Vector3(0f, 0f, h.Z);
        Vector3 b1 = p1 - new Vector3(0f, 0f, h.Z);
        Vector3 b2 = p2 - new Vector3(0f, 0f, h.Z);

        var mesh = new ArrayMesh();
        hullMesh = new ArrayMesh();

        // Surface 0: OuterFacade (front, back, exterior legs)
        var stOuter = new SurfaceTool();
        stOuter.Begin(Mesh.PrimitiveType.Triangles);
        AppendTriOutward(stOuter, f0, f1, f2, Vector3.Zero);
        AppendTriOutward(stOuter, b0, b2, b1, Vector3.Zero);
        AppendQuadOutward(stOuter, f0, f1, b1, b0, Vector3.Zero);
        AppendQuadOutward(stOuter, f2, f0, b0, b2, Vector3.Zero);
        stOuter.Commit(mesh);
        stOuter.Commit(hullMesh);

        // Surface 1: FractureInterior (sharp diagonal cut plane!)
        var stInner = new SurfaceTool();
        stInner.Begin(Mesh.PrimitiveType.Triangles);
        AppendQuadOutward(stInner, f1, f2, b2, b1, Vector3.Zero);
        stInner.Commit(mesh);
        stInner.Commit(hullMesh);

        if (addRebar)
        {
            // Surface 2: Rebar — 2 protruding bent steel reinforcing bars along cut diagonal
            var stRebar = new SurfaceTool();
            stRebar.Begin(Mesh.PrimitiveType.Triangles);
            Vector3 cutMid = (p1 + p2) * 0.5f;
            Vector3 cutOut = (cutMid - p0).Normalized();
            for (int r = 0; r < 2; r++)
            {
                float t = 0.28f + r * 0.44f;
                Vector3 anchor = p1.Lerp(p2, t) + new Vector3(0f, 0f, (r == 0 ? -0.25f : 0.25f) * h.Z);
                float rodLen = 0.22f + (float)rng.NextDouble() * 0.16f;
                Vector3 dir = (cutOut + new Vector3(((float)rng.NextDouble() - 0.5f) * 0.35f, ((float)rng.NextDouble() - 0.5f) * 0.35f, ((float)rng.NextDouble() - 0.5f) * 0.2f)).Normalized();
                Basis rodBasis = Basis.LookingAt(dir, Mathf.Abs(dir.Y) > 0.9f ? Vector3.Right : Vector3.Up);
                AppendRotatedBox(stRebar, new Vector3(0.022f, 0.022f, rodLen), new Transform3D(rodBasis, anchor + dir * (rodLen * 0.4f)));
            }
            stRebar.Commit(mesh);
            roles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FractureInterior, SurfaceSlotRole.Rebar];
        }
        else
        {
            roles = [SurfaceSlotRole.OuterFacade, SurfaceSlotRole.FractureInterior];
        }

        return mesh;
    }

    private static float[] BuildJitteredCuts(float minVal, float maxVal, int count, Random rng)
    {
        float[] cuts = new float[count + 1];
        cuts[0] = minVal;
        cuts[count] = maxVal;
        float span = maxVal - minVal;
        float step = span / count;

        for (int i = 1; i < count; i++)
        {
            float jitter = ((float)rng.NextDouble() * 2f - 1f) * step * 0.22f;
            cuts[i] = minVal + i * step + jitter;
        }
        return cuts;
    }

    // -------------------------------------------------------------------------
    // Clean Beveled Geometry Builders (Box-Projected UVs + Outward Normals)
    // -------------------------------------------------------------------------

    private static ArrayMesh BuildBeveledBoxMesh(Vector3 size, float bevel, Vector3 center)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        AppendBeveledBox(st, size, bevel, center);
        return st.Commit();
    }

    private static void AppendBeveledBox(SurfaceTool st, Vector3 size, float bevel, Vector3 center)
    {
        float b = Mathf.Clamp(bevel, 0.002f, Mathf.Min(size.X, Mathf.Min(size.Y, size.Z)) * 0.22f);
        float hx = size.X * 0.5f;
        float hy = size.Y * 0.5f;
        float hz = size.Z * 0.5f;
        float ix = hx - b;
        float iy = hy - b;
        float iz = hz - b;

        AppendQuadOutward(st, center + new Vector3(-ix, hy, -iz), center + new Vector3(ix, hy, -iz), center + new Vector3(ix, hy, iz), center + new Vector3(-ix, hy, iz), center);
        AppendQuadOutward(st, center + new Vector3(-ix, -hy, iz), center + new Vector3(ix, -hy, iz), center + new Vector3(ix, -hy, -iz), center + new Vector3(-ix, -hy, -iz), center);
        AppendQuadOutward(st, center + new Vector3(hx, -iy, iz), center + new Vector3(hx, -iy, -iz), center + new Vector3(hx, iy, -iz), center + new Vector3(hx, iy, iz), center);
        AppendQuadOutward(st, center + new Vector3(-hx, -iy, -iz), center + new Vector3(-hx, -iy, iz), center + new Vector3(-hx, iy, iz), center + new Vector3(-hx, iy, -iz), center);
        AppendQuadOutward(st, center + new Vector3(-ix, -iy, hz), center + new Vector3(ix, -iy, hz), center + new Vector3(ix, iy, hz), center + new Vector3(-ix, iy, hz), center);
        AppendQuadOutward(st, center + new Vector3(ix, -iy, -hz), center + new Vector3(-ix, -iy, -hz), center + new Vector3(-ix, iy, -hz), center + new Vector3(ix, iy, -hz), center);

        AppendQuadOutward(st, center + new Vector3(-ix, hy, iz), center + new Vector3(ix, hy, iz), center + new Vector3(ix, iy, hz), center + new Vector3(-ix, iy, hz), center);
        AppendQuadOutward(st, center + new Vector3(ix, hy, -iz), center + new Vector3(-ix, hy, -iz), center + new Vector3(-ix, iy, -hz), center + new Vector3(ix, iy, -hz), center);
        AppendQuadOutward(st, center + new Vector3(ix, hy, iz), center + new Vector3(ix, hy, -iz), center + new Vector3(hx, iy, -iz), center + new Vector3(hx, iy, iz), center);
        AppendQuadOutward(st, center + new Vector3(-ix, hy, -iz), center + new Vector3(-ix, hy, iz), center + new Vector3(-hx, iy, iz), center + new Vector3(-hx, iy, -iz), center);

        AppendQuadOutward(st, center + new Vector3(-ix, -iy, hz), center + new Vector3(ix, -iy, hz), center + new Vector3(ix, -hy, iz), center + new Vector3(-ix, -hy, iz), center);
        AppendQuadOutward(st, center + new Vector3(ix, -iy, -hz), center + new Vector3(-ix, -iy, -hz), center + new Vector3(-ix, -hy, -iz), center + new Vector3(ix, -hy, -iz), center);
        AppendQuadOutward(st, center + new Vector3(hx, -iy, iz), center + new Vector3(hx, -iy, -iz), center + new Vector3(ix, -hy, -iz), center + new Vector3(ix, -hy, iz), center);
        AppendQuadOutward(st, center + new Vector3(-hx, -iy, -iz), center + new Vector3(-hx, -iy, iz), center + new Vector3(-ix, -hy, iz), center + new Vector3(-ix, -hy, -iz), center);

        AppendQuadOutward(st, center + new Vector3(ix, -iy, hz), center + new Vector3(hx, -iy, iz), center + new Vector3(hx, iy, iz), center + new Vector3(ix, iy, hz), center);
        AppendQuadOutward(st, center + new Vector3(hx, -iy, -iz), center + new Vector3(ix, -iy, -hz), center + new Vector3(ix, iy, -hz), center + new Vector3(hx, iy, -iz), center);
        AppendQuadOutward(st, center + new Vector3(-ix, -iy, -hz), center + new Vector3(-hx, -iy, -iz), center + new Vector3(-hx, iy, -iz), center + new Vector3(-ix, iy, -hz), center);
        AppendQuadOutward(st, center + new Vector3(-hx, -iy, iz), center + new Vector3(-ix, -iy, hz), center + new Vector3(-ix, iy, hz), center + new Vector3(-hx, iy, iz), center);

        AppendTriOutward(st, center + new Vector3(ix, hy, iz), center + new Vector3(hx, iy, iz), center + new Vector3(ix, iy, hz), center);
        AppendTriOutward(st, center + new Vector3(ix, hy, -iz), center + new Vector3(ix, iy, -hz), center + new Vector3(hx, iy, -iz), center);
        AppendTriOutward(st, center + new Vector3(-ix, hy, -iz), center + new Vector3(-hx, iy, -iz), center + new Vector3(-ix, iy, -hz), center);
        AppendTriOutward(st, center + new Vector3(-ix, hy, iz), center + new Vector3(-ix, iy, hz), center + new Vector3(-hx, iy, iz), center);

        AppendTriOutward(st, center + new Vector3(ix, -hy, iz), center + new Vector3(ix, -iy, hz), center + new Vector3(hx, -iy, iz), center);
        AppendTriOutward(st, center + new Vector3(ix, -hy, -iz), center + new Vector3(hx, -iy, -iz), center + new Vector3(ix, -iy, -hz), center);
        AppendTriOutward(st, center + new Vector3(-ix, -hy, -iz), center + new Vector3(-ix, -iy, -hz), center + new Vector3(-hx, -iy, -iz), center);
        AppendTriOutward(st, center + new Vector3(-ix, -hy, iz), center + new Vector3(-hx, -iy, iz), center + new Vector3(-ix, -iy, hz), center);
    }

    private static void AppendRotatedBox(SurfaceTool st, Vector3 size, Transform3D xform)
    {
        Vector3 h = size * 0.5f;
        Vector3[] c =
        [
            xform * new Vector3(-h.X, -h.Y, -h.Z),
            xform * new Vector3( h.X, -h.Y, -h.Z),
            xform * new Vector3( h.X, -h.Y,  h.Z),
            xform * new Vector3(-h.X, -h.Y,  h.Z),
            xform * new Vector3(-h.X,  h.Y, -h.Z),
            xform * new Vector3( h.X,  h.Y, -h.Z),
            xform * new Vector3( h.X,  h.Y,  h.Z),
            xform * new Vector3(-h.X,  h.Y,  h.Z)
        ];

        Vector3 center = xform.Origin;
        AppendQuadOutward(st, c[4], c[5], c[6], c[7], center);
        AppendQuadOutward(st, c[0], c[3], c[2], c[1], center);
        AppendQuadOutward(st, c[1], c[2], c[6], c[5], center);
        AppendQuadOutward(st, c[3], c[0], c[4], c[7], center);
        AppendQuadOutward(st, c[2], c[3], c[7], c[6], center);
        AppendQuadOutward(st, c[0], c[1], c[5], c[4], center);
    }

    private static ArrayMesh BuildWedgeMesh(Vector3 size)
    {
        float hx = size.X * 0.5f;
        float hz = size.Z * 0.5f;
        float sy = size.Y;

        Vector3 b0 = new(-hx, 0f, -hz);
        Vector3 b1 = new( hx, 0f, -hz);
        Vector3 b2 = new( hx, 0f,  hz);
        Vector3 b3 = new(-hx, 0f,  hz);
        Vector3 t0 = new(-hx, sy, -hz);
        Vector3 t1 = new( hx, sy, -hz);

        Vector3 center = new(0f, sy * 0.33f, -hz * 0.25f);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        AppendQuadOutward(st, b0, b3, b2, b1, center);
        AppendQuadOutward(st, b1, b0, t0, t1, center);
        AppendQuadOutward(st, t0, b3, b2, t1, center);
        AppendTriOutward(st, b0, t0, b3, center);
        AppendTriOutward(st, b1, b2, t1, center);

        return st.Commit();
    }

    private static void AppendQuadOutward(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 solidCenter)
    {
        AppendTriOutward(st, a, b, c, solidCenter);
        AppendTriOutward(st, a, c, d, solidCenter);
    }

    private static void AppendTriOutward(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 solidCenter)
    {
        Vector3 normal = (c - a).Cross(b - a);
        if (normal.LengthSquared() < 1e-10f) return;

        Vector3 triCenter = (a + b + c) * (1f / 3f);
        if (normal.Dot(triCenter - solidCenter) < 0f)
        {
            (b, c) = (c, b);
            normal = -normal;
        }
        normal = normal.Normalized();

        AddBoxProjectedVertex(st, a, normal);
        AddBoxProjectedVertex(st, b, normal);
        AddBoxProjectedVertex(st, c, normal);
    }

    private static void AddBoxProjectedVertex(SurfaceTool st, Vector3 p, Vector3 n)
    {
        float ax = Mathf.Abs(n.X);
        float ay = Mathf.Abs(n.Y);
        float az = Mathf.Abs(n.Z);
        Vector2 uv = ay >= ax && ay >= az
            ? new Vector2(p.X, p.Z) * 0.5f
            : (ax >= az ? new Vector2(p.Z, p.Y) * 0.5f : new Vector2(p.X, p.Y) * 0.5f);

        st.SetNormal(n);
        st.SetUV(uv);
        st.AddVertex(p);
    }
}
