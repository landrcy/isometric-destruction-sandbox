using System;
using System.Collections.Generic;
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

public sealed class IntactPieceTemplate
{
    public required Mesh MainMesh { get; init; }
    public Transform3D MainTransform { get; init; } = Transform3D.Identity;
    public required Shape3D CollisionShape { get; init; }
    public Transform3D ShapeTransform { get; init; } = Transform3D.Identity;

    public Mesh? GlassPaneMesh { get; init; }
    public Transform3D GlassTransform { get; init; } = Transform3D.Identity;
    public Shape3D? GlassCollisionShape { get; init; }
    public Transform3D GlassShapeTransform { get; init; } = Transform3D.Identity;
}

public sealed class FractureChunkTemplate
{
    public required Mesh ChunkMesh { get; init; }
    public required Shape3D ChunkShape { get; init; }
    public Vector3 LocalOffset { get; init; }
    public float MassFraction { get; init; } = 0.125f;
    public float BoundingRadius { get; init; } = 0.25f;
}

/// <summary>
/// Loads and caches intact and Voronoi-fractured .glb meshes with graceful beveled procedural
/// fallbacks so Engine 1 looks sharp even before Blender exports are imported.
/// </summary>
public sealed class StructuralMeshFactory
{
    public const string GlassPaneFracturePath = "res://assets/meshes/fractured/glass_pane_frac_a.glb";
    private const float JoltShrinkMargin = 0.006f;

    private readonly Dictionary<string, IntactPieceTemplate> _intactCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FractureChunkTemplate[]> _fractureCache = new(StringComparer.OrdinalIgnoreCase);

    public static Vector3 ToGodot(NumVec3 v) => new(v.X, v.Y, v.Z);
    public static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);

    public static float RotYToRadians(int rotY) =>
        -(((rotY % 4) + 4) % 4) * (Mathf.Pi * 0.5f);

    public static void ApplyInstanceThermalStress(
        GeometryInstance3D inst,
        float charAmount,
        float sootAmount,
        float wetness,
        float stressRatio,
        bool localTriplanar = false)
    {
        inst.SetInstanceShaderParameter("u_char", Mathf.Clamp(charAmount, 0f, 1f));
        inst.SetInstanceShaderParameter("u_soot", Mathf.Clamp(sootAmount, 0f, 1f));
        inst.SetInstanceShaderParameter("u_wetness", Mathf.Clamp(wetness, 0f, 1f));
        inst.SetInstanceShaderParameter("u_stress_ratio", Mathf.Clamp(stressRatio, 0f, 1.5f));
        inst.SetInstanceShaderParameter("u_local_triplanar", localTriplanar ? 1.0f : 0.0f);
    }

    public static Material GetSharedPbrMaterial(MaterialSpec spec, bool isGlassPane = false)
    {
        try
        {
            return isGlassPane
                ? PbrMaterialFactory.GetGlassPaneMaterial()
                : PbrMaterialFactory.GetMaterial(spec);
        }
        catch
        {
            return BuildFallbackStandardMaterial(spec, isGlassPane);
        }
    }

    private static StandardMaterial3D BuildFallbackStandardMaterial(MaterialSpec spec, bool isGlassPane)
    {
        var mat = new StandardMaterial3D
        {
            AlbedoColor = isGlassPane
                ? new Color(0.75f, 0.90f, 0.94f, 0.34f)
                : Color.FromHtml(spec.AlbedoHex),
            Roughness = isGlassPane ? 0.08f : spec.Roughness,
            Metallic = isGlassPane ? 0.05f : spec.Metallic
        };
        if (isGlassPane || spec.Transmission > 0.1f)
        {
            mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
            var c = mat.AlbedoColor;
            c.A = Mathf.Clamp(1.0f - spec.Transmission * 0.72f, 0.22f, 0.85f);
            mat.AlbedoColor = c;
        }
        return mat;
    }

    public void ClearCaches()
    {
        _intactCache.Clear();
        _fractureCache.Clear();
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

    public FractureChunkTemplate[] GetFractureTemplates(PieceSpec piece, MaterialSpec mat, int variantSeed)
    {
        string[] paths = piece.FractureVariantPaths;
        int variantIdx = paths.Length > 0 ? Math.Abs(variantSeed) % paths.Length : 0;
        string path = paths.Length > 0 ? paths[variantIdx] : string.Empty;
        string cacheKey = $"{piece.Id}|v{variantIdx}|{mat.FractureStyle}|{piece.FractureChunkCount}";

        if (_fractureCache.TryGetValue(cacheKey, out var cached))
            return cached;

        FractureChunkTemplate[]? loaded = !string.IsNullOrEmpty(path) ? TryLoadFractureGlb(path) : null;
        var chunks = loaded ?? BuildProceduralFractureChunks(piece, mat, variantSeed);
        _fractureCache[cacheKey] = chunks;
        return chunks;
    }

    public FractureChunkTemplate[] GetGlassPaneFractureTemplates(int variantSeed)
    {
        const string key = "__glass_pane__";
        if (_fractureCache.TryGetValue(key, out var cached))
            return cached;

        FractureChunkTemplate[]? loaded = TryLoadFractureGlb(GlassPaneFracturePath);
        if (loaded != null && loaded.Length > 0)
        {
            _fractureCache[key] = loaded;
            return loaded;
        }

        // Procedural crisp glass pane shards centered in the window opening (1.16m x 1.16m x 0.05m at y=1.0m)
        var pseudoPiece = new PieceSpec
        {
            Id = "glass_pane",
            SizeMeters = [1.16f, 1.16f, 0.05f],
            BevelWidth = 0.004f,
            FractureChunkCount = 8,
            GrainStretch = [1.0f, 1.0f, 0.25f]
        };
        var glassMat = new MaterialSpec { Id = "glass", FractureStyle = FractureArchetype.GlassShatter };
        var rawChunks = BuildProceduralFractureChunks(pseudoPiece, glassMat, variantSeed + 17);

        // Offset procedural glass shards upward so they match window opening center (Y=0.42..1.58)
        var shifted = new FractureChunkTemplate[rawChunks.Length];
        for (int i = 0; i < rawChunks.Length; i++)
        {
            shifted[i] = new FractureChunkTemplate
            {
                ChunkMesh = rawChunks[i].ChunkMesh,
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
    // GLB Loaders (Blender Forge Integration)
    // -------------------------------------------------------------------------

    private static IntactPieceTemplate? TryLoadIntactGlb(PieceSpec piece)
    {
        if (string.IsNullOrWhiteSpace(piece.IntactMeshPath) || !ResourceLoader.Exists(piece.IntactMeshPath))
            return null;

        try
        {
            var packed = ResourceLoader.Load<PackedScene>(piece.IntactMeshPath);
            if (packed == null) return null;

            Node root = packed.Instantiate();
            try
            {
                var mainMeshes = new List<(Mesh Mesh, Transform3D Xform)>();
                Mesh? glassMesh = null;
                Transform3D glassXform = Transform3D.Identity;

                CollectMeshesRecursive(root, Transform3D.Identity, mainMeshes, ref glassMesh, ref glassXform);
                if (mainMeshes.Count == 0) return null;

                Mesh combinedMain;
                Transform3D mainXform;
                if (mainMeshes.Count == 1)
                {
                    combinedMain = mainMeshes[0].Mesh;
                    mainXform = mainMeshes[0].Xform;
                }
                else
                {
                    combinedMain = CombineMeshes(mainMeshes);
                    mainXform = Transform3D.Identity;
                }

                Shape3D mainShape = BuildBestCollisionShape(piece, combinedMain, out Transform3D shapeXform);
                Shape3D? glassShape = null;
                Transform3D glassShapeXform = glassXform;
                if (glassMesh != null)
                {
                    var gaabb = glassMesh.GetAabb();
                    glassShape = new BoxShape3D
                    {
                        Size = new Vector3(
                            Mathf.Max(0.08f, gaabb.Size.X),
                            Mathf.Max(0.08f, gaabb.Size.Y),
                            Mathf.Max(0.08f, gaabb.Size.Z))
                    };
                    glassShapeXform = glassXform * new Transform3D(Basis.Identity, gaabb.GetCenter());
                }
                else if (piece.HasGlassPane)
                {
                    glassMesh = BuildBeveledBoxMesh(new Vector3(1.16f, 1.16f, 0.05f), 0.004f, new Vector3(0f, 1.0f, 0f));
                    glassXform = Transform3D.Identity;
                    glassShape = new BoxShape3D { Size = new Vector3(1.16f, 1.16f, 0.08f) };
                    glassShapeXform = new Transform3D(Basis.Identity, new Vector3(0f, 1.0f, 0f));
                }

                return new IntactPieceTemplate
                {
                    MainMesh = combinedMain,
                    MainTransform = mainXform,
                    CollisionShape = mainShape,
                    ShapeTransform = shapeXform,
                    GlassPaneMesh = glassMesh,
                    GlassTransform = glassXform,
                    GlassCollisionShape = glassShape,
                    GlassShapeTransform = glassShapeXform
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

    private static FractureChunkTemplate[]? TryLoadFractureGlb(string resPath)
    {
        if (string.IsNullOrWhiteSpace(resPath) || !ResourceLoader.Exists(resPath))
            return null;

        try
        {
            var packed = ResourceLoader.Load<PackedScene>(resPath);
            if (packed == null) return null;

            Node root = packed.Instantiate();
            try
            {
                var found = new List<(Mesh Mesh, Transform3D Xform)>();
                Mesh? unusedGlass = null;
                Transform3D unusedXform = Transform3D.Identity;
                CollectMeshesRecursive(root, Transform3D.Identity, found, ref unusedGlass, ref unusedXform, separateGlass: false);

                if (found.Count == 0) return null;

                var chunks = new List<FractureChunkTemplate>(found.Count);
                float totalVol = 0f;
                var volumes = new float[found.Count];

                for (int i = 0; i < found.Count; i++)
                {
                    var (mesh, xform) = found[i];
                    var aabb = mesh.GetAabb();
                    float vol = Mathf.Max(0.002f, aabb.Size.X * aabb.Size.Y * aabb.Size.Z);
                    volumes[i] = vol;
                    totalVol += vol;
                }

                for (int i = 0; i < found.Count; i++)
                {
                    var (mesh, xform) = found[i];
                    Mesh centeredMesh = RecenterMeshToOrigin(mesh, xform, out Vector3 worldCentroid, out float radius);
                    Shape3D shape;
                    try
                    {
                        shape = centeredMesh.CreateConvexShape(clean: true, simplify: true);
                    }
                    catch
                    {
                        var caabb = centeredMesh.GetAabb();
                        shape = new BoxShape3D
                        {
                            Size = new Vector3(
                                Mathf.Max(0.06f, caabb.Size.X),
                                Mathf.Max(0.06f, caabb.Size.Y),
                                Mathf.Max(0.06f, caabb.Size.Z))
                        };
                    }

                    chunks.Add(new FractureChunkTemplate
                    {
                        ChunkMesh = centeredMesh,
                        ChunkShape = shape,
                        LocalOffset = worldCentroid,
                        MassFraction = totalVol > 0.0001f ? volumes[i] / totalVol : 1f / found.Count,
                        BoundingRadius = radius
                    });
                }

                return chunks.ToArray();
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

    private static void CollectMeshesRecursive(
        Node node,
        Transform3D parentXform,
        List<(Mesh Mesh, Transform3D Xform)> outMeshes,
        ref Mesh? glassMesh,
        ref Transform3D glassXform,
        bool separateGlass = true)
    {
        Transform3D curXform = parentXform;
        if (node is Node3D n3)
        {
            curXform = parentXform * n3.Transform;
        }

        if (node is MeshInstance3D mi && mi.Mesh != null)
        {
            if (separateGlass && node.Name.ToString().Contains("GlassPane", StringComparison.OrdinalIgnoreCase))
            {
                glassMesh = mi.Mesh;
                glassXform = curXform;
            }
            else
            {
                outMeshes.Add((mi.Mesh, curXform));
            }
        }

        int childCount = node.GetChildCount();
        for (int i = 0; i < childCount; i++)
        {
            CollectMeshesRecursive(node.GetChild(i), curXform, outMeshes, ref glassMesh, ref glassXform, separateGlass);
        }
    }

    private static Mesh CombineMeshes(List<(Mesh Mesh, Transform3D Xform)> parts)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        foreach (var (mesh, xform) in parts)
        {
            int surfCount = mesh.GetSurfaceCount();
            for (int s = 0; s < surfCount; s++)
            {
                var mdt = new MeshDataTool();
                if (mdt.CreateFromSurface(mesh as ArrayMesh ?? BakeToArrayMesh(mesh, s), 0) != Error.Ok)
                    continue;

                var normalBasis = xform.Basis.Inverse().Transposed();
                int faceCount = mdt.GetFaceCount();
                for (int f = 0; f < faceCount; f++)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        int vi = mdt.GetFaceVertex(f, k);
                        st.SetNormal((normalBasis * mdt.GetVertexNormal(vi)).Normalized());
                        st.SetUV(mdt.GetVertexUV(vi));
                        st.AddVertex(xform * mdt.GetVertex(vi));
                    }
                }
            }
        }

        return st.Commit();
    }

    private static ArrayMesh BakeToArrayMesh(Mesh src, int surfaceIdx)
    {
        var arr = new ArrayMesh();
        var arrays = src.SurfaceGetArrays(surfaceIdx);
        arr.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return arr;
    }

    private static Mesh RecenterMeshToOrigin(Mesh src, Transform3D xform, out Vector3 centroid, out float radius)
    {
        // Transform vertices into piece-local space, compute exact AABB center, then shift vertices so origin = centroid
        var verts = new List<Vector3>(64);
        var norms = new List<Vector3>(64);
        var uvs = new List<Vector2>(64);
        var normalBasis = xform.Basis.Inverse().Transposed();

        Vector3 minV = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 maxV = new(float.MinValue, float.MinValue, float.MinValue);

        int surfCount = src.GetSurfaceCount();
        for (int s = 0; s < surfCount; s++)
        {
            var arrays = src.SurfaceGetArrays(s);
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

            int count = idxArr != null ? idxArr.Length : vArr.Length;
            for (int k = 0; k < count; k++)
            {
                int vi = idxArr != null ? idxArr[k] : k;
                Vector3 wp = xform * vArr[vi];
                minV = minV.Min(wp);
                maxV = maxV.Max(wp);
                verts.Add(wp);
                norms.Add(nArr != null && vi < nArr.Length ? (normalBasis * nArr[vi]).Normalized() : Vector3.Up);
                uvs.Add(uvArr != null && vi < uvArr.Length ? uvArr[vi] : Vector2.Zero);
            }
        }

        if (verts.Count == 0)
        {
            centroid = xform.Origin;
            radius = 0.2f;
            return src;
        }

        centroid = (minV + maxV) * 0.5f;
        radius = Mathf.Max(0.08f, (maxV - minV).Length() * 0.5f);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        for (int i = 0; i < verts.Count; i++)
        {
            st.SetNormal(norms[i]);
            st.SetUV(uvs[i]);
            st.AddVertex(verts[i] - centroid);
        }
        return st.Commit();
    }

    private static Shape3D BuildBestCollisionShape(PieceSpec piece, Mesh mainMesh, out Transform3D shapeXform)
    {
        if (piece.Id is "sloped_roof" or "stairs")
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
    // Procedural Beveled Architectural Intact Meshes (Bottom-Center Origin 0,0,0)
    // -------------------------------------------------------------------------

    private static IntactPieceTemplate BuildProceduralIntactTemplate(PieceSpec piece)
    {
        float sx = piece.SizeMeters.Length > 0 ? piece.SizeMeters[0] : 2.0f;
        float sy = piece.SizeMeters.Length > 1 ? piece.SizeMeters[1] : 2.0f;
        float sz = piece.SizeMeters.Length > 2 ? piece.SizeMeters[2] : 0.35f;
        float bevel = Mathf.Clamp(piece.BevelWidth, 0.008f, 0.04f);

        Mesh mainMesh;
        Shape3D mainShape;
        Transform3D shapeXform;
        Mesh? glassMesh = null;
        Shape3D? glassShape = null;
        Transform3D glassShapeXform = Transform3D.Identity;

        switch (piece.Id)
        {
            case "window_wall":
            {
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                // Bottom sill, top lintel, left jamb, right jamb surrounding 1.16m x 1.16m opening
                AppendBeveledBox(st, new Vector3(sx, 0.42f, sz), bevel, new Vector3(0f, 0.21f, 0f));
                AppendBeveledBox(st, new Vector3(sx, 0.42f, sz), bevel, new Vector3(0f, sy - 0.21f, 0f));
                float sideW = (sx - 1.16f) * 0.5f;
                AppendBeveledBox(st, new Vector3(sideW, 1.16f, sz), bevel, new Vector3(-(1.16f + sideW) * 0.5f, 1.0f, 0f));
                AppendBeveledBox(st, new Vector3(sideW, 1.16f, sz), bevel, new Vector3((1.16f + sideW) * 0.5f, 1.0f, 0f));
                mainMesh = st.Commit();

                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));

                glassMesh = BuildBeveledBoxMesh(new Vector3(1.16f, 1.16f, 0.05f), 0.004f, new Vector3(0f, 1.0f, 0f));
                glassShape = new BoxShape3D { Size = new Vector3(1.16f, 1.16f, 0.10f) };
                glassShapeXform = new Transform3D(Basis.Identity, new Vector3(0f, 1.0f, 0f));
                break;
            }

            case "pillar":
            {
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                AppendBeveledBox(st, new Vector3(sx * 1.18f, 0.18f, sz * 1.18f), bevel, new Vector3(0f, 0.09f, 0f));
                AppendBeveledBox(st, new Vector3(sx, sy - 0.36f, sz), bevel, new Vector3(0f, sy * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(sx * 1.18f, 0.18f, sz * 1.18f), bevel, new Vector3(0f, sy - 0.09f, 0f));
                mainMesh = st.Commit();

                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));
                break;
            }

            case "beam":
            {
                // Architectural I-beam profile along X
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                float flangeH = sy * 0.22f;
                float webH = sy - 2f * flangeH;
                AppendBeveledBox(st, new Vector3(sx, flangeH, sz), bevel * 0.6f, new Vector3(0f, flangeH * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(sx, webH, sz * 0.34f), bevel * 0.4f, new Vector3(0f, sy * 0.5f, 0f));
                AppendBeveledBox(st, new Vector3(sx, flangeH, sz), bevel * 0.6f, new Vector3(0f, sy - flangeH * 0.5f, 0f));
                mainMesh = st.Commit();

                mainShape = new BoxShape3D { Size = new Vector3(sx, sy, sz) };
                shapeXform = new Transform3D(Basis.Identity, new Vector3(0f, sy * 0.5f, 0f));
                break;
            }

            case "sloped_roof":
            {
                mainMesh = BuildWedgeMesh(new Vector3(sx, sy, sz));
                mainShape = mainMesh.CreateConvexShape(clean: true, simplify: true);
                shapeXform = Transform3D.Identity;
                break;
            }

            case "stairs":
            {
                const int steps = 6;
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                float stepD = sz / steps;
                float stepH = sy / steps;
                for (int i = 0; i < steps; i++)
                {
                    float h = (i + 1) * stepH;
                    float zCenter = -sz * 0.5f + (i + 0.5f) * stepD;
                    AppendBeveledBox(st, new Vector3(sx, h, stepD), bevel * 0.5f, new Vector3(0f, h * 0.5f, zCenter));
                }
                mainMesh = st.Commit();
                mainShape = mainMesh.CreateConvexShape(clean: true, simplify: true);
                shapeXform = Transform3D.Identity;
                break;
            }

            case "support_brace":
            {
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                // Top chord, bottom chord, vertical post, and stepped diagonal truss segments
                AppendBeveledBox(st, new Vector3(sx, 0.24f, sz), bevel * 0.7f, new Vector3(0f, sy - 0.12f, 0f));
                AppendBeveledBox(st, new Vector3(0.24f, sy, sz), bevel * 0.7f, new Vector3(-sx * 0.5f + 0.12f, sy * 0.5f, 0f));
                // Diagonal brace bar built as rotated box vertices
                AppendRotatedBox(
                    st,
                    new Vector3(sx * 1.18f, 0.22f, sz * 0.85f),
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
            MainTransform = Transform3D.Identity,
            CollisionShape = mainShape,
            ShapeTransform = shapeXform,
            GlassPaneMesh = glassMesh,
            GlassTransform = Transform3D.Identity,
            GlassCollisionShape = glassShape,
            GlassShapeTransform = glassShapeXform
        };
    }

    // -------------------------------------------------------------------------
    // Procedural Beveled Voronoi Sub-Block Fallback Fracture Generator
    // -------------------------------------------------------------------------

    private static FractureChunkTemplate[] BuildProceduralFractureChunks(PieceSpec piece, MaterialSpec mat, int seed)
    {
        float sx = piece.SizeMeters.Length > 0 ? piece.SizeMeters[0] : 2.0f;
        float sy = piece.SizeMeters.Length > 1 ? piece.SizeMeters[1] : 2.0f;
        float sz = piece.SizeMeters.Length > 2 ? piece.SizeMeters[2] : 0.35f;

        int targetCount = Math.Clamp(piece.FractureChunkCount, 4, 14);
        var rng = new Random(seed * 48611 ^ piece.Id.GetHashCode() ^ (int)mat.FractureStyle * 919);

        // Choose subdivision grid tailored to piece shape & fracture archetype
        int nx, ny, nz;
        switch (mat.FractureStyle)
        {
            case FractureArchetype.Splinter:
                // Elongated timber splinters along dominant piece axis
                if (sy >= sx && sy >= sz) { nx = 2; ny = 2; nz = 1; }
                else { nx = 2; ny = 1; nz = Math.Max(2, targetCount / 2); }
                break;
            case FractureArchetype.Masonry:
                // Crisp brick masonry blocks
                nx = sx >= 1.2f ? 3 : 2;
                ny = sy >= 1.2f ? 3 : 1;
                nz = sz >= 1.2f ? 2 : 1;
                break;
            case FractureArchetype.GlassShatter:
                nx = 3;
                ny = sy >= 0.8f ? 3 : 1;
                nz = sz >= 0.8f ? 2 : 1;
                break;
            case FractureArchetype.MetalBend:
                nx = sx >= 1.2f ? 2 : 1;
                ny = sy >= 1.2f ? 2 : 1;
                nz = sz >= 1.2f ? 2 : 1;
                break;
            default:
                // Slab / concrete chunks
                nx = sx >= 1.2f ? 3 : 1;
                ny = sy >= 1.2f ? 2 : 1;
                nz = sz >= 1.2f ? 2 : 1;
                break;
        }

        // Guarantee at least 4 chunks
        if (nx * ny * nz < 4)
        {
            if (sx >= sy && sx >= sz) nx = Math.Max(nx, 2);
            if (sy >= sz) ny = Math.Max(ny, 2);
            else nz = Math.Max(nz, 2);
        }

        float[] cutsX = BuildJitteredCuts(-sx * 0.5f, sx * 0.5f, nx, rng);
        float[] cutsY = BuildJitteredCuts(0f, sy, ny, rng);
        float[] cutsZ = BuildJitteredCuts(-sz * 0.5f, sz * 0.5f, nz, rng);

        var chunks = new List<FractureChunkTemplate>(nx * ny * nz);
        float totalVol = 0f;
        var rawBoxes = new List<(Vector3 Center, Vector3 Size, float Vol)>(nx * ny * nz);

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

                    float w = Mathf.Max(0.05f, maxX - minX);
                    float h = Mathf.Max(0.05f, maxY - minY);
                    float d = Mathf.Max(0.05f, maxZ - minZ);
                    Vector3 center = new((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, (minZ + maxZ) * 0.5f);
                    float vol = w * h * d;
                    totalVol += vol;
                    rawBoxes.Add((center, new Vector3(w, h, d), vol));
                }
            }
        }

        foreach (var (center, size, vol) in rawBoxes)
        {
            float bevel = Mathf.Min(piece.BevelWidth, Mathf.Min(size.X, Mathf.Min(size.Y, size.Z)) * 0.18f);
            // Slight angular shear per Voronoi chunk so shards look fractured rather than uniform cubes
            Mesh chunkMesh = BuildSkewedBeveledShardMesh(size, bevel, rng);
            Shape3D chunkShape;
            try
            {
                chunkShape = chunkMesh.CreateConvexShape(clean: true, simplify: true);
            }
            catch
            {
                chunkShape = new BoxShape3D { Size = size };
            }

            chunks.Add(new FractureChunkTemplate
            {
                ChunkMesh = chunkMesh,
                ChunkShape = chunkShape,
                LocalOffset = center,
                MassFraction = totalVol > 0.0001f ? vol / totalVol : 1f / rawBoxes.Count,
                BoundingRadius = size.Length() * 0.5f
            });
        }

        return chunks.ToArray();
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
    // Clean Beveled Geometry Builders (Box-Projected UVs + Flat/Sharp Normals)
    // -------------------------------------------------------------------------

    private static ArrayMesh BuildBeveledBoxMesh(Vector3 size, float bevel, Vector3 center)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        AppendBeveledBox(st, size, bevel, center);
        return st.Commit();
    }

    private static ArrayMesh BuildSkewedBeveledShardMesh(Vector3 size, float bevel, Random rng)
    {
        // Build a slightly irregular convex faceted block (Voronoi-like beveled shard centered at origin)
        Vector3 half = size * 0.5f;
        float jx = ((float)rng.NextDouble() - 0.5f) * size.X * 0.14f;
        float jy = ((float)rng.NextDouble() - 0.5f) * size.Y * 0.14f;
        float jz = ((float)rng.NextDouble() - 0.5f) * size.Z * 0.14f;

        Vector3[] c =
        [
            new(-half.X + jx * 0.4f, -half.Y, -half.Z - jz * 0.3f),
            new( half.X - jx * 0.3f, -half.Y + jy * 0.2f, -half.Z),
            new( half.X, -half.Y,  half.Z + jz * 0.4f),
            new(-half.X - jx * 0.2f, -half.Y - jy * 0.2f,  half.Z),
            new(-half.X,  half.Y - jy * 0.3f, -half.Z + jz * 0.3f),
            new( half.X + jx * 0.3f,  half.Y, -half.Z - jz * 0.2f),
            new( half.X - jx * 0.4f,  half.Y + jy * 0.2f,  half.Z),
            new(-half.X + jx * 0.2f,  half.Y,  half.Z - jz * 0.3f),
        ];

        // Inset slightly by bevel for crisp micro-chamfer silhouette without risking degenerate tris
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // 6 faces oriented outward from shard center (0,0,0)
        AppendQuadOutward(st, c[4], c[5], c[6], c[7], Vector3.Zero); // +Y
        AppendQuadOutward(st, c[0], c[3], c[2], c[1], Vector3.Zero); // -Y
        AppendQuadOutward(st, c[1], c[2], c[6], c[5], Vector3.Zero); // +X
        AppendQuadOutward(st, c[3], c[0], c[4], c[7], Vector3.Zero); // -X
        AppendQuadOutward(st, c[2], c[3], c[7], c[6], Vector3.Zero); // +Z
        AppendQuadOutward(st, c[0], c[1], c[5], c[4], Vector3.Zero); // -Z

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

        // 6 main inset faces
        AppendQuadOutward(st, center + new Vector3(-ix, hy, -iz), center + new Vector3(ix, hy, -iz), center + new Vector3(ix, hy, iz), center + new Vector3(-ix, hy, iz), center);
        AppendQuadOutward(st, center + new Vector3(-ix, -hy, iz), center + new Vector3(ix, -hy, iz), center + new Vector3(ix, -hy, -iz), center + new Vector3(-ix, -hy, -iz), center);
        AppendQuadOutward(st, center + new Vector3(hx, -iy, iz), center + new Vector3(hx, -iy, -iz), center + new Vector3(hx, iy, -iz), center + new Vector3(hx, iy, iz), center);
        AppendQuadOutward(st, center + new Vector3(-hx, -iy, -iz), center + new Vector3(-hx, -iy, iz), center + new Vector3(-hx, iy, iz), center + new Vector3(-hx, iy, -iz), center);
        AppendQuadOutward(st, center + new Vector3(-ix, -iy, hz), center + new Vector3(ix, -iy, hz), center + new Vector3(ix, iy, hz), center + new Vector3(-ix, iy, hz), center);
        AppendQuadOutward(st, center + new Vector3(ix, -iy, -hz), center + new Vector3(-ix, -iy, -hz), center + new Vector3(-ix, iy, -hz), center + new Vector3(ix, iy, -hz), center);

        // 12 crisp 45-degree chamfer strips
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

        // 8 corner bevel triangles (watertight closed shell)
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

        // Interior centroid of the wedge prism
        Vector3 center = new(0f, sy * 0.33f, -hz * 0.25f);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        AppendQuadOutward(st, b0, b3, b2, b1, center); // Bottom
        AppendQuadOutward(st, b1, b0, t0, t1, center); // Back vertical face (-Z)
        AppendQuadOutward(st, t0, b3, b2, t1, center); // Sloped roof face
        AppendTriOutward(st, b0, t0, b3, center);      // Left gable (-X)
        AppendTriOutward(st, b1, b2, t1, center);      // Right gable (+X)

        return st.Commit();
    }

    private static void AppendQuadOutward(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 solidCenter)
    {
        AppendTriOutward(st, a, b, c, solidCenter);
        AppendTriOutward(st, a, c, d, solidCenter);
    }

    private static void AppendTriOutward(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 solidCenter)
    {
        // Godot front-face winding is clockwise when viewed from outside: outward normal = (c - a) x (b - a)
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
