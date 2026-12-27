using System;
using System.Collections.Generic;
using System.Threading;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;
using SysVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Props;

/// <summary>
/// Canonical 3D physics collision layer bitmasks matching project.godot [layer_names].
/// </summary>
public static class PhysicsLayers
{
    public const uint Baseplate       = 1u << 0; // Layer 1
    public const uint StaticStructure = 1u << 1; // Layer 2
    public const uint CompoundIsland  = 1u << 2; // Layer 3
    public const uint VoronoiShard    = 1u << 3; // Layer 4
    public const uint InteractiveProp = 1u << 4; // Layer 5
    public const uint ToolProjectile  = 1u << 5; // Layer 6
    public const uint WaterProxy      = 1u << 6; // Layer 7

    public const uint SolidWorld       = Baseplate | StaticStructure | CompoundIsland | VoronoiShard | InteractiveProp;
    public const uint Destructible     = StaticStructure | CompoundIsland | VoronoiShard | InteractiveProp;
    public const uint GrabbableDynamic = CompoundIsland | VoronoiShard | InteractiveProp;
    public const uint C4Attachable     = Baseplate | StaticStructure | CompoundIsland | VoronoiShard | InteractiveProp;
    public const uint PropCollideMask  = Baseplate | StaticStructure | CompoundIsland | VoronoiShard | InteractiveProp | ToolProjectile;
}

/// <summary>
/// Shared convex-hull builders (never CylinderShape3D), GLB visual loaders,
/// structural node resolvers, and blast flash VFX helpers.
/// </summary>
public static class PropPhysicsUtil
{
    private static int _nextPropBodyId = 500_000;
    private static int _nextToolBodyId = 700_000;

    public static int AllocatePropBodyId() => Interlocked.Increment(ref _nextPropBodyId);
    public static int AllocateToolBodyId() => Interlocked.Increment(ref _nextToolBodyId);

    public static SysVec3 ToSys(Vector3 v) => new(v.X, v.Y, v.Z);
    public static Vector3 ToGodot(SysVec3 v) => new(v.X, v.Y, v.Z);

    /// <summary>
    /// Builds a watertight beveled polygonal prism convex hull centered at (0,0,0)
    /// for barrels and cylindrical drums (strictly avoiding CylinderShape3D in Jolt).
    /// </summary>
    public static ConvexPolygonShape3D CreateBeveledCylinderConvexShape(
        float radius,
        float height,
        int sides = 12,
        float bevel = 0.045f)
    {
        sides = Math.Clamp(sides, 8, 20);
        float halfH = MathF.Max(0.05f, height * 0.5f);
        float b = MathF.Min(bevel, MathF.Min(radius * 0.25f, halfH * 0.25f));
        float innerR = MathF.Max(0.02f, radius - b);
        float rimY = MathF.Max(0.01f, halfH - b);

        var pts = new Vector3[sides * 4];
        int idx = 0;
        for (int i = 0; i < sides; i++)
        {
            float ang = (MathF.Tau * i) / sides;
            float cx = MathF.Cos(ang);
            float sz = MathF.Sin(ang);

            pts[idx++] = new Vector3(cx * innerR, -halfH, sz * innerR);
            pts[idx++] = new Vector3(cx * radius, -rimY,  sz * radius);
            pts[idx++] = new Vector3(cx * radius,  rimY,  sz * radius);
            pts[idx++] = new Vector3(cx * innerR,  halfH, sz * innerR);
        }

        return new ConvexPolygonShape3D { Points = pts };
    }

    /// <summary>
    /// Builds a dome-capped convex hull centered at (0,0,0) for the Pressurized Fuel Tank
    /// so it rolls, tips, and skitters dynamically without CylinderShape3D edge snagging.
    /// </summary>
    public static ConvexPolygonShape3D CreateTankConvexShape(
        float radius,
        float height,
        int sides = 12)
    {
        sides = Math.Clamp(sides, 8, 16);
        float halfH = MathF.Max(0.1f, height * 0.5f);
        float capH = MathF.Min(radius * 0.45f, halfH * 0.32f);
        float bodyY = MathF.Max(0.05f, halfH - capH);
        float midCapY = bodyY + capH * 0.65f;
        float midCapR = radius * 0.68f;

        var pts = new Vector3[sides * 4 + 2];
        int idx = 0;
        for (int i = 0; i < sides; i++)
        {
            float ang = (MathF.Tau * i) / sides;
            float cx = MathF.Cos(ang);
            float sz = MathF.Sin(ang);

            pts[idx++] = new Vector3(cx * midCapR, -midCapY, sz * midCapR);
            pts[idx++] = new Vector3(cx * radius,  -bodyY,   sz * radius);
            pts[idx++] = new Vector3(cx * radius,   bodyY,   sz * radius);
            pts[idx++] = new Vector3(cx * midCapR,  midCapY, sz * midCapR);
        }

        pts[idx++] = new Vector3(0f, -halfH, 0f);
        pts[idx++] = new Vector3(0f,  halfH, 0f);

        return new ConvexPolygonShape3D { Points = pts };
    }

    /// <summary>
    /// Builds a chamfered heavy cast-iron block convex hull centered at (0,0,0) for Drop-Weights.
    /// </summary>
    public static ConvexPolygonShape3D CreateChamferedBlockConvexShape(
        float widthX,
        float heightY,
        float depthZ,
        float chamfer = 0.14f)
    {
        float hx = MathF.Max(0.1f, widthX * 0.5f);
        float hy = MathF.Max(0.1f, heightY * 0.5f);
        float hz = MathF.Max(0.1f, depthZ * 0.5f);
        float c = MathF.Min(chamfer, MathF.Min(hx, MathF.Min(hy, hz)) * 0.35f);

        var pts = new List<Vector3>(24);
        int[] signs = [-1, 1];
        foreach (int sx in signs)
        {
            foreach (int sy in signs)
            {
                foreach (int sz in signs)
                {
                    pts.Add(new Vector3(sx * (hx - c), sy * hy,       sz * (hz - c)));
                    pts.Add(new Vector3(sx * hx,       sy * (hy - c), sz * (hz - c)));
                    pts.Add(new Vector3(sx * (hx - c), sy * (hy - c), sz * hz));
                }
            }
        }

        return new ConvexPolygonShape3D { Points = pts.ToArray() };
    }

    /// <summary>
    /// Attempts to load a .glb scene and center its visual meshes at local (0,0,0)
    /// so bottom-origin Blender exports align perfectly with centered RigidBody3D hulls.
    /// </summary>
    public static bool TryLoadGlbCentered(string meshPath, out Node3D? centeredRoot, out List<MeshInstance3D> meshInstances)
    {
        centeredRoot = null;
        meshInstances = new List<MeshInstance3D>();
        if (string.IsNullOrWhiteSpace(meshPath) || !ResourceLoader.Exists(meshPath))
            return false;

        try
        {
            var packed = ResourceLoader.Load<PackedScene>(meshPath);
            if (packed == null)
                return false;

            var inst = packed.Instantiate();
            if (inst is not Node3D sceneRoot)
            {
                inst?.QueueFree();
                return false;
            }

            CollectMeshesAndBounds(sceneRoot, Transform3D.Identity, meshInstances, out Aabb combined, out bool hasBounds);
            if (!hasBounds || meshInstances.Count == 0)
            {
                sceneRoot.QueueFree();
                return false;
            }

            var wrapper = new Node3D { Name = "GlbVisualRoot" };
            sceneRoot.Position = -combined.GetCenter();
            wrapper.AddChild(sceneRoot);
            centeredRoot = wrapper;
            return true;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[PropPhysicsUtil] Could not load GLB '{meshPath}', using procedural studio mesh: {ex.Message}");
            return false;
        }
    }

    private static void CollectMeshesAndBounds(
        Node node,
        Transform3D parentXform,
        List<MeshInstance3D> dst,
        out Aabb merged,
        out bool hasAny)
    {
        merged = new Aabb();
        hasAny = false;

        Transform3D local = parentXform;
        if (node is Node3D n3d)
            local = parentXform * n3d.Transform;

        if (node is MeshInstance3D mi && mi.Mesh != null)
        {
            dst.Add(mi);
            Aabb aabb = TransformAabb(local, mi.Mesh.GetAabb());
            merged = aabb;
            hasAny = true;
        }

        foreach (Node child in node.GetChildren())
        {
            CollectMeshesAndBounds(child, local, dst, out Aabb childBox, out bool childHas);
            if (childHas)
            {
                merged = hasAny ? merged.Merge(childBox) : childBox;
                hasAny = true;
            }
        }
    }

    private static Aabb TransformAabb(Transform3D xf, Aabb aabb)
    {
        Vector3 min = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        Vector3 max = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

        for (int i = 0; i < 8; i++)
        {
            Vector3 corner = aabb.GetEndpoint(i);
            Vector3 w = xf * corner;
            min = new Vector3(MathF.Min(min.X, w.X), MathF.Min(min.Y, w.Y), MathF.Min(min.Z, w.Z));
            max = new Vector3(MathF.Max(max.X, w.X), MathF.Max(max.Y, w.Y), MathF.Max(max.Z, w.Z));
        }

        return new Aabb(min, max - min);
    }

    /// <summary>
    /// Ensures every MeshInstance3D under visualRoot has an owned mutable StandardMaterial3D
    /// for live emissive cook-off / heat feedback without mutating shared resources.
    /// </summary>
    public static List<StandardMaterial3D> CloneMaterialsForEmissivePulse(List<MeshInstance3D> meshes, Color fallbackAlbedo, float roughness = 0.45f, float metallic = 0.25f)
    {
        var mats = new List<StandardMaterial3D>();
        foreach (var mi in meshes)
        {
            if (mi == null || mi.Mesh == null) continue;
            if (mi.MaterialOverride is StandardMaterial3D existingOverride)
            {
                var copy = (StandardMaterial3D)existingOverride.Duplicate();
                mi.MaterialOverride = copy;
                mats.Add(copy);
                continue;
            }

            int surfCount = mi.Mesh.GetSurfaceCount();
            if (surfCount <= 0)
            {
                var mat = new StandardMaterial3D
                {
                    AlbedoColor = fallbackAlbedo,
                    Roughness = roughness,
                    Metallic = metallic
                };
                mi.MaterialOverride = mat;
                mats.Add(mat);
                continue;
            }

            for (int s = 0; s < surfCount; s++)
            {
                var src = mi.GetActiveMaterial(s);
                StandardMaterial3D copy;
                if (src is StandardMaterial3D std)
                {
                    copy = (StandardMaterial3D)std.Duplicate();
                }
                else
                {
                    copy = new StandardMaterial3D
                    {
                        AlbedoColor = fallbackAlbedo,
                        Roughness = roughness,
                        Metallic = metallic
                    };
                }
                mi.SetSurfaceOverrideMaterial(s, copy);
                mats.Add(copy);
            }
        }
        return mats;
    }

    /// <summary>
    /// Resolves a StructuralEngine node ID from a collided/raycasted StaticBody3D, checking
    /// common metadata keys first and falling back to nudged FindNearestNode / GridPos lookup.
    /// </summary>
    public static int TryResolveStructuralNodeId(GodotObject? collider, Vector3 hitPos, Vector3 hitNormal = default)
    {
        var structural = SandboxServices.Instance?.Structural;
        if (structural == null)
            return -1;

        if (collider is Node node)
        {
            int fromMeta = TryReadNodeIdMeta(node);
            if (fromMeta >= 0 && structural.TryGetNodeInfo(fromMeta, out _, out _, out _, out _, out _))
                return fromMeta;

            if (node.GetParent() is Node parent)
            {
                int fromParent = TryReadNodeIdMeta(parent);
                if (fromParent >= 0 && structural.TryGetNodeInfo(fromParent, out _, out _, out _, out _, out _))
                    return fromParent;
            }
        }

        // Nudge slightly inside the struck surface so thin walls/slabs resolve to their owning cell.
        Vector3 probe = hitNormal.LengthSquared() > 0.01f
            ? hitPos - hitNormal.Normalized() * 0.22f
            : hitPos;

        int nearest = structural.FindNearestNode(probe, 1.85f);
        if (nearest >= 0)
            return nearest;

        var gp = GridPos.FromWorld(ToSys(probe));
        if (structural.TryGetNodeAt(gp, out int gridNode))
            return gridNode;

        return structural.FindNearestNode(hitPos, 2.25f);
    }

    private static int TryReadNodeIdMeta(Node node)
    {
        ReadOnlySpan<string> keys = ["node_id", "NodeId", "structural_node_id", "struct_node_id"];
        foreach (string key in keys)
        {
            if (node.HasMeta(key))
            {
                Variant v = node.GetMeta(key);
                if (v.VariantType == Variant.Type.Int)
                    return v.AsInt32();
            }
        }
        return -1;
    }

    /// <summary>
    /// Checks whether a collider belongs to a given physics layer mask.
    /// </summary>
    public static bool HasPhysicsLayer(GodotObject? collider, uint layerMask)
    {
        return collider is CollisionObject3D co && (co.CollisionLayer & layerMask) != 0;
    }

    /// <summary>
    /// Returns true if the collider is an active Stage 1/2/3 fractured debris shard.
    /// </summary>
    public static bool IsVoronoiShardCollider(GodotObject? collider)
    {
        if (HasPhysicsLayer(collider, PhysicsLayers.VoronoiShard))
            return true;
        return collider is Node n && n.HasMeta("is_voronoi_shard");
    }

    /// <summary>
    /// Creates a crisp self-cleaning fiery flash + shockwave ring VFX on blast detonation.
    /// </summary>
    public static void SpawnBlastFlashVfx(Node parent, Vector3 worldPos, float radius, Color coreColor)
    {
        if (parent == null || !GodotObject.IsInstanceValid(parent))
            return;

        var fx = new BlastFlashVfx();
        parent.AddChild(fx);
        fx.Initialize(worldPos, radius, coreColor);
    }
}

/// <summary>
/// Ultra-brief cinema-grade detonation flash: a blinding 0.14s incandescent core flash
/// paired with a razor-thin luminous white-gold-cyan additive air-pressure shockwave rim
/// that expands rapidly and fades completely within 0.28s (zero lingering opaque rings).
/// </summary>
public partial class BlastFlashVfx : Node3D
{
    private const float TotalDurationSec = 0.28f;
    private const float CoreFlashDurationSec = 0.14f;
    private const float OuterRimDurationSec = 0.22f;
    private const float FlashLightDurationSec = 0.18f;

    private MeshInstance3D? _coreMesh;
    private MeshInstance3D? _ringMesh;
    private MeshInstance3D? _outerRimMesh;
    private OmniLight3D? _flashLight;
    private StandardMaterial3D? _coreMat;
    private StandardMaterial3D? _ringMat;
    private StandardMaterial3D? _outerRimMat;
    private Color _coreFlashColor;
    private float _elapsed;
    private float _coreMaxRadius = 2.2f;
    private float _ringMaxRadius = 6.5f;
    private float _lightPeakEnergy = 8.0f;

    private static readonly Color RimHotColor  = new(1.0f, 0.95f, 0.82f);
    private static readonly Color RimCoolColor = new(0.72f, 0.95f, 1.0f);

    public void Initialize(Vector3 worldPos, float radius, Color coreColor)
    {
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        GlobalPosition = new Vector3(worldPos.X, MathF.Max(worldPos.Y, 0.14f), worldPos.Z);

        _coreMaxRadius = Math.Clamp(radius * 0.42f, 0.85f, 3.0f);
        _ringMaxRadius = Math.Clamp(radius * 0.95f, 2.2f, 8.2f);
        _coreFlashColor = coreColor.Lerp(new Color(1.0f, 0.98f, 0.90f), 0.72f);

        // 1. Brief 0.14s blinding incandescent core flash sphere (additive, zero muddy alpha)
        _coreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
            AlbedoColor = new Color(_coreFlashColor.R, _coreFlashColor.G, _coreFlashColor.B, 0.95f),
            EmissionEnabled = true,
            Emission = _coreFlashColor,
            EmissionEnergyMultiplier = 6.2f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        _coreMesh = new MeshInstance3D
        {
            Mesh = new SphereMesh { Radius = 0.5f, Height = 1.0f, RadialSegments = 18, Rings = 10 },
            MaterialOverride = _coreMat,
            Scale = new Vector3(0.45f, 0.45f, 0.45f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_coreMesh);

        // 2. Razor-thin luminous white-gold-cyan air-pressure shockwave rim (0.28s max)
        _ringMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
            AlbedoColor = new Color(RimHotColor.R, RimHotColor.G, RimHotColor.B, 0.88f),
            EmissionEnabled = true,
            Emission = RimHotColor,
            EmissionEnergyMultiplier = 4.2f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        _ringMesh = new MeshInstance3D
        {
            Mesh = new TorusMesh { InnerRadius = 0.968f, OuterRadius = 1.0f, Rings = 40, RingSegments = 10 },
            MaterialOverride = _ringMat,
            Scale = new Vector3(0.45f, 0.055f, 0.45f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_ringMesh);

        // 3. Delicate hairline leading cyan-white air condensation rim (0.22s max)
        _outerRimMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
            AlbedoColor = new Color(RimCoolColor.R, RimCoolColor.G, RimCoolColor.B, 0.45f),
            EmissionEnabled = true,
            Emission = RimCoolColor,
            EmissionEnergyMultiplier = 2.4f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        _outerRimMesh = new MeshInstance3D
        {
            Mesh = new TorusMesh { InnerRadius = 0.984f, OuterRadius = 1.0f, Rings = 40, RingSegments = 8 },
            MaterialOverride = _outerRimMat,
            Scale = new Vector3(0.55f, 0.035f, 0.55f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_outerRimMesh);

        // 4. Short-lived detonation illumination pop
        _lightPeakEnergy = Math.Clamp(radius * 1.35f, 4.5f, 13.0f);
        _flashLight = new OmniLight3D
        {
            LightColor = _coreFlashColor,
            LightEnergy = _lightPeakEnergy,
            OmniRange = Math.Clamp(radius * 2.1f, 6.0f, 20.0f),
            ShadowEnabled = false,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_flashLight);
    }

    public override void _Process(double delta)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            QueueFree();
            return;
        }

        _elapsed += (float)delta;
        if (_elapsed >= TotalDurationSec)
        {
            QueueFree();
            return;
        }

        // Core flash sphere: blinding over 0..0.14s, then immediately hidden
        if (_coreMesh != null && _coreMat != null)
        {
            if (_elapsed >= CoreFlashDurationSec)
            {
                _coreMesh.Visible = false;
            }
            else
            {
                float ct = _elapsed / CoreFlashDurationSec;
                float cEase = 1.0f - MathF.Pow(1.0f - ct, 3.0f);
                float cFade = MathF.Pow(1.0f - ct, 2.4f);
                float s = Mathf.Lerp(0.45f, _coreMaxRadius, cEase);
                _coreMesh.Scale = new Vector3(s, s, s);
                _coreMat.AlbedoColor = new Color(_coreFlashColor.R * cFade, _coreFlashColor.G * cFade, _coreFlashColor.B * cFade, cFade * 0.92f);
                _coreMat.EmissionEnergyMultiplier = 6.2f * cFade;
            }
        }

        // Primary air-pressure rim: fast quartic expansion, sharp luminous decay to 0 at 0.28s
        if (_ringMesh != null && _ringMat != null)
        {
            float rt = MathF.Min(1.0f, _elapsed / TotalDurationSec);
            float rEase = 1.0f - MathF.Pow(1.0f - rt, 4.0f);
            float rFade = MathF.Pow(1.0f - rt, 2.5f);
            float rs = Mathf.Lerp(0.50f, _ringMaxRadius, rEase);
            _ringMesh.Scale = new Vector3(rs, Mathf.Lerp(0.065f, 0.025f, rt), rs);

            Color rimCol = RimHotColor.Lerp(RimCoolColor, MathF.Min(1.0f, rt * 1.25f));
            _ringMat.AlbedoColor = new Color(rimCol.R * rFade, rimCol.G * rFade, rimCol.B * rFade, rFade * 0.85f);
            _ringMat.Emission = rimCol;
            _ringMat.EmissionEnergyMultiplier = 4.2f * rFade;
        }

        // Secondary leading hairline condensation rim: vanishes cleanly by 0.22s
        if (_outerRimMesh != null && _outerRimMat != null)
        {
            if (_elapsed >= OuterRimDurationSec)
            {
                _outerRimMesh.Visible = false;
            }
            else
            {
                float ot = _elapsed / OuterRimDurationSec;
                float oEase = 1.0f - MathF.Pow(1.0f - ot, 3.5f);
                float oFade = MathF.Pow(1.0f - ot, 2.2f);
                float ors = Mathf.Lerp(0.60f, _ringMaxRadius * 1.14f, oEase);
                _outerRimMesh.Scale = new Vector3(ors, 0.03f, ors);
                _outerRimMat.AlbedoColor = new Color(RimCoolColor.R * oFade, RimCoolColor.G * oFade, RimCoolColor.B * oFade, oFade * 0.45f);
                _outerRimMat.EmissionEnergyMultiplier = 2.4f * oFade;
            }
        }

        // Illumination pop decays sharply over 0.18s
        if (_flashLight != null)
        {
            float lt = MathF.Min(1.0f, _elapsed / FlashLightDurationSec);
            _flashLight.LightEnergy = MathF.Pow(1.0f - lt, 2.5f) * _lightPeakEnergy;
        }
    }
}
