#if TOOLS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Godot;

namespace DestructionSandbox.Editor;

/// <summary>
/// Custom Engine #1 (Wave 4 Godot Auto-Importer half):
/// Godot 4 C# EditorScenePostImport processor for triangular/Voronoi fractured `.glb` scenes
/// under `res://assets/meshes/fractured/`.
///
/// For each fractured piece variant, this post-importer:
///   1. Collects all chunk `MeshInstance3D` nodes in deterministic order.
///   2. Separates structural body surfaces (`OuterFacade`, `FractureInterior`, `GlassPane`) from
///      protruding steel `Rebar` surfaces so bent rebar rods never bloat Jolt physics hulls or
///      cause spawn interpenetration.
///   3. Builds a simplified `ConvexPolygonShape3D` hull per chunk from the structural body only
///      and stores it in chunk metadata (`fracture_convex_shape`, `fracture_hull_points`).
///   4. Computes exact signed-tetrahedron structural volumes and normalized volume-proportional
///      mass ratios (`fracture_volume_m3`, `fracture_mass_ratio`, summing to 1.0).
///   5. Records multi-slot / rebar metadata on chunks + root node and logs concise chunk stats.
/// </summary>
[Tool]
public partial class FracturePostImporter : EditorScenePostImport
{
    public const string FracturedAssetsPrefix = "/assets/meshes/fractured/";
    private const float MinChunkVolumeM3 = 1e-5f;
    private const float ConvexCollisionMargin = 0.004f;
    private const int MaxFallbackHullPoints = 64;

    private readonly record struct ChunkImportStats(
        MeshInstance3D Node,
        int Index,
        float VolumeM3,
        Vector3 CentroidLocal,
        Vector3 AabbSize,
        int BodyTriangleCount,
        int RebarTriangleCount,
        int SurfaceCount,
        bool HasInteriorSlot,
        bool HasAsphaltSlot,
        bool HasRoofShingleSlot,
        bool HasRoofMembraneSlot,
        bool HasRebarSlot,
        ConvexPolygonShape3D ConvexShape);

    public override GodotObject _PostImport(Node scene)
    {
        if (scene == null)
        {
            return scene!;
        }

        string sourceFile = (GetSourceFile() ?? string.Empty).Replace('\\', '/');
        if (!IsFracturedAssetPath(sourceFile))
        {
            return scene;
        }

        var meshNodes = new List<MeshInstance3D>();
        CollectMeshInstances(scene, meshNodes);
        if (meshNodes.Count == 0)
        {
            GD.PushWarning($"[FracturePostImporter] No MeshInstance3D chunks found in '{sourceFile}'.");
            return scene;
        }

        meshNodes.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        var chunkStats = new List<ChunkImportStats>(meshNodes.Count);
        float totalVolume = 0f;
        int totalBodyTriangles = 0;
        int totalRebarTriangles = 0;
        int rebarChunkCount = 0;

        for (int i = 0; i < meshNodes.Count; i++)
        {
            MeshInstance3D chunkNode = meshNodes[i];
            Mesh? mesh = chunkNode.Mesh;
            if (mesh == null)
            {
                continue;
            }

            ExtractStructuralBodyGeometry(
                mesh,
                out Vector3[] bodyFaces,
                out Aabb bodyAabb,
                out ArrayMesh? bodyOnlyMesh,
                out int rebarTriCount,
                out int surfCount,
                out bool hasInteriorSlot,
                out bool hasAsphaltSlot,
                out bool hasRoofShingleSlot,
                out bool hasRoofMembraneSlot,
                out bool hasRebarSlot);

            int bodyTriCount = bodyFaces.Length / 3;
            totalBodyTriangles += bodyTriCount;
            totalRebarTriangles += rebarTriCount;
            if (hasRebarSlot)
            {
                rebarChunkCount++;
            }

            ComputeVolumeAndCentroid(bodyFaces, bodyAabb, out float volumeM3, out Vector3 centroidLocal);
            Mesh hullSourceMesh = hasRebarSlot && bodyOnlyMesh != null ? bodyOnlyMesh : mesh;
            ConvexPolygonShape3D convexShape = BuildSimplifiedConvexHull(hullSourceMesh, bodyFaces);

            totalVolume += volumeM3;
            chunkStats.Add(new ChunkImportStats(
                chunkNode,
                chunkStats.Count,
                volumeM3,
                centroidLocal,
                bodyAabb.Size,
                bodyTriCount,
                rebarTriCount,
                surfCount,
                hasInteriorSlot,
                hasAsphaltSlot,
                hasRoofShingleSlot,
                hasRoofMembraneSlot,
                hasRebarSlot,
                convexShape));
        }

        if (chunkStats.Count == 0)
        {
            GD.PushWarning($"[FracturePostImporter] All MeshInstance3D nodes lacked Mesh resources in '{sourceFile}'.");
            return scene;
        }

        float invTotalVol = 1.0f / MathF.Max(MinChunkVolumeM3, totalVolume);
        float[] massRatios = new float[chunkStats.Count];
        float minMassRatio = float.MaxValue;
        float maxMassRatio = 0f;
        int minHullPts = int.MaxValue;
        int maxHullPts = 0;
        int totalHullPts = 0;

        for (int i = 0; i < chunkStats.Count; i++)
        {
            ChunkImportStats stats = chunkStats[i];
            float massRatio = stats.VolumeM3 * invTotalVol;
            massRatios[i] = massRatio;

            if (massRatio < minMassRatio) minMassRatio = massRatio;
            if (massRatio > maxMassRatio) maxMassRatio = massRatio;

            Vector3[] hullPts = stats.ConvexShape.Points ?? Array.Empty<Vector3>();
            int hullCount = hullPts.Length;
            if (hullCount < minHullPts) minHullPts = hullCount;
            if (hullCount > maxHullPts) maxHullPts = hullCount;
            totalHullPts += hullCount;

            MeshInstance3D node = stats.Node;
            node.SetMeta("fracture_chunk_index", stats.Index);
            node.SetMeta("fracture_volume_m3", stats.VolumeM3);
            node.SetMeta("fracture_mass_ratio", massRatio);
            node.SetMeta("fracture_centroid_local", stats.CentroidLocal);
            node.SetMeta("fracture_aabb_size", stats.AabbSize);
            node.SetMeta("fracture_triangle_count", stats.BodyTriangleCount);
            node.SetMeta("fracture_rebar_triangles", stats.RebarTriangleCount);
            node.SetMeta("fracture_surface_count", stats.SurfaceCount);
            node.SetMeta("fracture_has_interior_slot", stats.HasInteriorSlot);
            node.SetMeta("fracture_has_asphalt_slot", stats.HasAsphaltSlot);
            node.SetMeta("fracture_has_roof_shingle_slot", stats.HasRoofShingleSlot);
            node.SetMeta("fracture_has_roof_membrane_slot", stats.HasRoofMembraneSlot);
            node.SetMeta("fracture_has_rebar", stats.HasRebarSlot);
            node.SetMeta("fracture_convex_shape", stats.ConvexShape);
            node.SetMeta("fracture_hull_points", hullPts);
            node.SetMeta("fracture_hull_point_count", hullCount);
        }

        float avgHullPts = (float)totalHullPts / chunkStats.Count;
        scene.SetMeta("is_fractured_piece", true);
        scene.SetMeta("fracture_source_file", sourceFile);
        scene.SetMeta("fracture_chunk_count", chunkStats.Count);
        scene.SetMeta("fracture_total_volume_m3", totalVolume);
        scene.SetMeta("fracture_total_triangles", totalBodyTriangles);
        scene.SetMeta("fracture_rebar_chunk_count", rebarChunkCount);
        scene.SetMeta("fracture_total_rebar_triangles", totalRebarTriangles);
        scene.SetMeta("fracture_mass_ratios", massRatios);
        scene.SetMeta("fracture_avg_hull_points", avgHullPts);

        string fileName = Path.GetFileName(sourceFile);
        GD.Print(string.Create(
            CultureInfo.InvariantCulture,
            $"[FracturePostImporter] {fileName}: {chunkStats.Count} chunks ({rebarChunkCount} w/ rebar), " +
            $"totalVol={totalVolume:0.000} m³, bodyTris={totalBodyTriangles}, rebarTris={totalRebarTriangles}, " +
            $"hullPts={minHullPts}..{maxHullPts} (avg {avgHullPts:0.1}), " +
            $"massRatio={minMassRatio:0.000}..{maxMassRatio:0.000}"));

        return scene;
    }

    private static bool IsFracturedAssetPath(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return false;
        }

        return normalizedPath.Contains(FracturedAssetsPrefix, StringComparison.OrdinalIgnoreCase)
            || normalizedPath.StartsWith("assets/meshes/fractured/", StringComparison.OrdinalIgnoreCase);
    }

    private static void CollectMeshInstances(Node root, List<MeshInstance3D> results)
    {
        if (root is MeshInstance3D meshInstance)
        {
            results.Add(meshInstance);
        }

        int childCount = root.GetChildCount();
        for (int i = 0; i < childCount; i++)
        {
            CollectMeshInstances(root.GetChild(i), results);
        }
    }

    /// <summary>
    /// Extracts triangle soup and a structural-body-only `ArrayMesh` (including `OuterFacade`,
    /// `FractureInterior`, `AsphaltRoad`, `RoofShingle`, `RoofMembrane`, `FrameMetal`, `GlassPane`
    /// while excluding protruding `Rebar`) so Jolt hulls and mass ratios strictly match the body.
    /// </summary>
    private static void ExtractStructuralBodyGeometry(
        Mesh mesh,
        out Vector3[] bodyFaces,
        out Aabb bodyAabb,
        out ArrayMesh? bodyOnlyMesh,
        out int rebarTriangleCount,
        out int surfaceCount,
        out bool hasInteriorSlot,
        out bool hasAsphaltSlot,
        out bool hasRoofShingleSlot,
        out bool hasRoofMembraneSlot,
        out bool hasRebarSlot)
    {
        surfaceCount = mesh.GetSurfaceCount();
        rebarTriangleCount = 0;
        hasInteriorSlot = false;
        hasAsphaltSlot = false;
        hasRoofShingleSlot = false;
        hasRoofMembraneSlot = false;
        hasRebarSlot = false;
        bodyOnlyMesh = null;

        if (surfaceCount <= 0)
        {
            bodyFaces = mesh.GetFaces();
            bodyAabb = mesh.GetAabb();
            return;
        }

        var bodyFaceList = new List<Vector3>(128);
        var structuralMesh = new ArrayMesh();
        bool hasAnyBodyVertex = false;
        Vector3 minV = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 maxV = new(float.MinValue, float.MinValue, float.MinValue);

        for (int s = 0; s < surfaceCount; s++)
        {
            Material? mat = mesh.SurfaceGetMaterial(s);
            string matName = mat?.ResourceName ?? string.Empty;
            bool isRebar = matName.Contains("Rebar", StringComparison.OrdinalIgnoreCase);
            bool isInterior = matName.Contains("FractureInterior", StringComparison.OrdinalIgnoreCase)
                || matName.Contains("Interior", StringComparison.OrdinalIgnoreCase);
            bool isAsphalt = matName.Contains("AsphaltRoad", StringComparison.OrdinalIgnoreCase)
                || matName.Contains("Asphalt", StringComparison.OrdinalIgnoreCase);
            bool isRoofShingle = matName.Contains("RoofShingle", StringComparison.OrdinalIgnoreCase);
            bool isRoofMembrane = matName.Contains("RoofMembrane", StringComparison.OrdinalIgnoreCase);

            if (isInterior) hasInteriorSlot = true;
            if (isAsphalt) hasAsphaltSlot = true;
            if (isRoofShingle) hasRoofShingleSlot = true;
            if (isRoofMembrane) hasRoofMembraneSlot = true;

            Godot.Collections.Array arrays = mesh.SurfaceGetArrays(s);
            if (arrays.Count <= (int)Mesh.ArrayType.Vertex)
            {
                continue;
            }

            Vector3[] verts = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            int[] indices = arrays.Count > (int)Mesh.ArrayType.Index && arrays[(int)Mesh.ArrayType.Index].VariantType != Variant.Type.Nil
                ? arrays[(int)Mesh.ArrayType.Index].AsInt32Array()
                : Array.Empty<int>();

            int triIndexCount = indices.Length > 0 ? indices.Length : verts.Length;

            if (isRebar)
            {
                hasRebarSlot = true;
                rebarTriangleCount += triIndexCount / 3;
                continue;
            }

            structuralMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

            int triLimit = triIndexCount - (triIndexCount % 3);
            for (int k = 0; k < triLimit; k++)
            {
                int vi = indices.Length > 0 ? indices[k] : k;
                if ((uint)vi >= (uint)verts.Length)
                {
                    continue;
                }
                Vector3 p = verts[vi];
                bodyFaceList.Add(p);
                minV = minV.Min(p);
                maxV = maxV.Max(p);
                hasAnyBodyVertex = true;
            }
        }

        if (hasAnyBodyVertex)
        {
            bodyFaces = bodyFaceList.ToArray();
            bodyAabb = new Aabb(minV, maxV - minV);
            bodyOnlyMesh = structuralMesh.GetSurfaceCount() > 0 ? structuralMesh : null;
        }
        else
        {
            bodyFaces = mesh.GetFaces();
            bodyAabb = mesh.GetAabb();
        }
    }

    /// <summary>
    /// Computes closed-mesh signed tetrahedron volume and volume-weighted local centroid
    /// using the divergence theorem on the structural triangle soup.
    /// </summary>
    private static void ComputeVolumeAndCentroid(
        Vector3[] faces,
        Aabb aabb,
        out float volumeM3,
        out Vector3 centroidLocal)
    {
        double signedVol6 = 0.0;
        double cx = 0.0;
        double cy = 0.0;
        double cz = 0.0;

        int triVertLimit = faces.Length - (faces.Length % 3);
        for (int i = 0; i < triVertLimit; i += 3)
        {
            Vector3 v0 = faces[i];
            Vector3 v1 = faces[i + 1];
            Vector3 v2 = faces[i + 2];

            Vector3 cross = v1.Cross(v2);
            double vol6 = v0.X * cross.X + v0.Y * cross.Y + v0.Z * cross.Z;
            signedVol6 += vol6;

            cx += (v0.X + v1.X + v2.X) * vol6;
            cy += (v0.Y + v1.Y + v2.Y) * vol6;
            cz += (v0.Z + v1.Z + v2.Z) * vol6;
        }

        double absVol = Math.Abs(signedVol6) / 6.0;
        if (absVol > MinChunkVolumeM3 && Math.Abs(signedVol6) > 1e-12)
        {
            volumeM3 = (float)absVol;
            double invDenom = 1.0 / (4.0 * signedVol6);
            centroidLocal = new Vector3(
                (float)(cx * invDenom),
                (float)(cy * invDenom),
                (float)(cz * invDenom));
            return;
        }

        Vector3 size = aabb.Size;
        float boxVol = MathF.Abs(size.X * size.Y * size.Z);
        volumeM3 = MathF.Max(MinChunkVolumeM3, boxVol * 0.5f);
        centroidLocal = aabb.GetCenter();
    }

    /// <summary>
    /// Builds a clean simplified `ConvexPolygonShape3D` for Jolt collision, using Godot's
    /// native `Mesh.CreateConvexShape(clean: true, simplify: true)` with a deduplicated fallback.
    /// </summary>
    private static ConvexPolygonShape3D BuildSimplifiedConvexHull(Mesh mesh, Vector3[] faces)
    {
        ConvexPolygonShape3D? shape = null;
        try
        {
            shape = mesh.CreateConvexShape(clean: true, simplify: true);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[FracturePostImporter] CreateConvexShape failed ({ex.Message}); using deduplicated fallback.");
        }

        if (shape != null && shape.Points != null && shape.Points.Length >= 4)
        {
            shape.Margin = ConvexCollisionMargin;
            return shape;
        }

        var unique = new List<Vector3>(Math.Min(MaxFallbackHullPoints, faces.Length));
        var seen = new HashSet<(int, int, int)>();
        for (int i = 0; i < faces.Length && unique.Count < MaxFallbackHullPoints; i++)
        {
            Vector3 p = faces[i];
            var key = (
                (int)MathF.Round(p.X * 500f),
                (int)MathF.Round(p.Y * 500f),
                (int)MathF.Round(p.Z * 500f));
            if (seen.Add(key))
            {
                unique.Add(p);
            }
        }

        return new ConvexPolygonShape3D
        {
            Points = unique.ToArray(),
            Margin = ConvexCollisionMargin
        };
    }
}
#endif
