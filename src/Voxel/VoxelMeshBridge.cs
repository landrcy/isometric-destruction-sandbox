using System;
using System.Collections.Generic;
using Godot;
using SysVec2 = System.Numerics.Vector2;
using SysVec3 = System.Numerics.Vector3;
using SysVec4 = System.Numerics.Vector4;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Godot 4.6 C# bridge converting pure-C# <see cref="VoxelMeshData"/> payloads produced by
/// <see cref="VoxelGreedyMesher"/> into GPU-ready <see cref="ArrayMesh"/> resources and pooled
/// Jolt-safe <see cref="CollisionShape3D"/> / <see cref="BoxShape3D"/> hierarchies.
///
/// Surface &amp; vertex channel layout (matched 1:1 with voxel_pbr.gdshader &amp; voxel_glass.gdshader):
///   - Opaque surface ("voxel_opaque"):
///       Vertex  (Vector3[]), Normal (Vector3[]), Color (Color[]: rgb=sRGB albedo, a=corner AO),
///       TexUV   (Vector2[]: voxel-unit face UVs),
///       Custom0 (float[] packed RgbaFloat: r=roughness, g=metallic, b=char, a=state flag),
///       Index   (int[]).
///   - Translucent glass surface ("voxel_glass", optional):
///       Vertex  (Vector3[]), Normal (Vector3[]), Color (Color[]: rgb=sRGB glass tint, a=corner AO),
///       Index   (int[]).
/// </summary>
public static class VoxelMeshBridge
{
    public const string VoxelPbrShaderPath = "res://assets/shaders/voxel_pbr.gdshader";
    public const string VoxelGlassShaderPath = "res://assets/shaders/voxel_glass.gdshader";

    private static readonly Mesh.ArrayFormat OpaqueCustom0FormatFlag =
        (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift);

    private static Material? _cachedOpaqueMaterial;
    private static Material? _cachedGlassMaterial;

    /// <summary>
    /// Returns the shared cached opaque voxel PBR material (<c>voxel_pbr.gdshader</c>),
    /// falling back cleanly to a vertex-colored <see cref="StandardMaterial3D"/> if the shader
    /// cannot be loaded in a headless/stripped environment.
    /// </summary>
    public static Material GetOpaqueMaterial()
    {
        if (_cachedOpaqueMaterial != null && GodotObject.IsInstanceValid(_cachedOpaqueMaterial))
            return _cachedOpaqueMaterial;

        Shader? shader = TryLoadShader(VoxelPbrShaderPath);
        if (shader != null)
        {
            _cachedOpaqueMaterial = new ShaderMaterial { Shader = shader };
            return _cachedOpaqueMaterial;
        }

        _cachedOpaqueMaterial = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            VertexColorIsSrgb = true,
            Roughness = 0.84f,
            Metallic = 0.02f,
            CullMode = BaseMaterial3D.CullModeEnum.Back
        };
        return _cachedOpaqueMaterial;
    }

    /// <summary>
    /// Returns the shared cached translucent architectural glass material (<c>voxel_glass.gdshader</c>),
    /// falling back cleanly to a translucent <see cref="StandardMaterial3D"/> if unavailable.
    /// </summary>
    public static Material GetGlassMaterial()
    {
        if (_cachedGlassMaterial != null && GodotObject.IsInstanceValid(_cachedGlassMaterial))
            return _cachedGlassMaterial;

        Shader? shader = TryLoadShader(VoxelGlassShaderPath);
        if (shader != null)
        {
            _cachedGlassMaterial = new ShaderMaterial { Shader = shader };
            return _cachedGlassMaterial;
        }

        _cachedGlassMaterial = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.OpaqueOnly,
            VertexColorUseAsAlbedo = true,
            VertexColorIsSrgb = true,
            AlbedoColor = new Color(0.62f, 0.80f, 0.92f, 0.44f),
            Roughness = 0.06f,
            Metallic = 0.08f,
            CullMode = BaseMaterial3D.CullModeEnum.Back
        };
        return _cachedGlassMaterial;
    }

    /// <summary>
    /// Clears cached material references (useful on scene teardown or shader hot-reload).
    /// </summary>
    public static void ClearMaterialCache()
    {
        _cachedOpaqueMaterial = null;
        _cachedGlassMaterial = null;
    }

    /// <summary>
    /// Packs a pure-C# <see cref="VoxelMeshData"/> into a Godot <see cref="ArrayMesh"/> with
    /// Surface 0 = opaque PBR (when present) and optional translucent glass surface, assigning
    /// cached shared <see cref="ShaderMaterial"/>s directly to each surface.
    /// Returns <see langword="null"/> if the mesh data contains neither opaque nor glass geometry.
    /// </summary>
    public static ArrayMesh? BuildGodotMesh(VoxelMeshData? data)
    {
        if (data == null || (!data.HasOpaque && !data.HasGlass))
            return null;

        var mesh = new ArrayMesh();
        int surfaceIdx = 0;

        if (data.HasOpaque && data.OpaquePositions.Length > 0 && data.OpaqueIndices.Length > 0)
        {
            int vCount = data.OpaquePositions.Length;
            var verts = new Vector3[vCount];
            var norms = new Vector3[vCount];
            var colors = new Color[vCount];
            var uvs = new Vector2[vCount];
            var uv2s = new Vector2[vCount];
            var custom0 = new float[vCount * 4];

            SysVec3[] srcPos = data.OpaquePositions;
            SysVec3[] srcNrm = data.OpaqueNormals;
            SysVec4[] srcCol = data.OpaqueColors;
            SysVec4[] srcCus = data.OpaqueCustom0;
            SysVec2[] srcUv = data.OpaqueUvs;
            SysVec2[] srcUv2 = data.OpaqueUv2;

            bool hasNrm = srcNrm.Length >= vCount;
            bool hasCol = srcCol.Length >= vCount;
            bool hasCus = srcCus.Length >= vCount;
            bool hasUv = srcUv.Length >= vCount;
            bool hasUv2 = srcUv2.Length >= vCount;

            for (int i = 0; i < vCount; i++)
            {
                SysVec3 p = srcPos[i];
                verts[i] = new Vector3(p.X, p.Y, p.Z);

                if (hasNrm)
                {
                    SysVec3 n = srcNrm[i];
                    norms[i] = new Vector3(n.X, n.Y, n.Z);
                }
                else
                {
                    norms[i] = Vector3.Up;
                }

                if (hasCol)
                {
                    SysVec4 c = srcCol[i];
                    colors[i] = new Color(c.X, c.Y, c.Z, c.W);
                }
                else
                {
                    colors[i] = Colors.White;
                }

                if (hasUv)
                {
                    SysVec2 uv = srcUv[i];
                    uvs[i] = new Vector2(uv.X, uv.Y);
                }

                if (hasUv2)
                {
                    SysVec2 uv2 = srcUv2[i];
                    uv2s[i] = new Vector2(uv2.X, uv2.Y);
                }

                int ci = i * 4;
                if (hasCus)
                {
                    SysVec4 c0 = srcCus[i];
                    custom0[ci + 0] = c0.X;
                    custom0[ci + 1] = c0.Y;
                    custom0[ci + 2] = c0.Z;
                    custom0[ci + 3] = c0.W;
                }
                else
                {
                    custom0[ci + 0] = 0.85f;
                    custom0[ci + 1] = 0.0f;
                    custom0[ci + 2] = 0.0f;
                    custom0[ci + 3] = 0.0f;
                }
            }

            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = verts;
            arrays[(int)Mesh.ArrayType.Normal] = norms;
            arrays[(int)Mesh.ArrayType.Color] = colors;
            arrays[(int)Mesh.ArrayType.TexUV] = uvs;
            arrays[(int)Mesh.ArrayType.TexUV2] = uv2s;
            arrays[(int)Mesh.ArrayType.Custom0] = custom0;
            arrays[(int)Mesh.ArrayType.Index] = data.OpaqueIndices;

            mesh.AddSurfaceFromArrays(
                Mesh.PrimitiveType.Triangles,
                arrays,
                flags: OpaqueCustom0FormatFlag);

            mesh.SurfaceSetName(surfaceIdx, "voxel_opaque");
            mesh.SurfaceSetMaterial(surfaceIdx, GetOpaqueMaterial());
            surfaceIdx++;
        }

        if (data.HasGlass && data.GlassPositions.Length > 0 && data.GlassIndices.Length > 0)
        {
            int gCount = data.GlassPositions.Length;
            var gVerts = new Vector3[gCount];
            var gNorms = new Vector3[gCount];
            var gColors = new Color[gCount];

            SysVec3[] srcPos = data.GlassPositions;
            SysVec3[] srcNrm = data.GlassNormals;
            SysVec4[] srcCol = data.GlassColors;

            bool hasNrm = srcNrm.Length >= gCount;
            bool hasCol = srcCol.Length >= gCount;

            for (int i = 0; i < gCount; i++)
            {
                SysVec3 p = srcPos[i];
                gVerts[i] = new Vector3(p.X, p.Y, p.Z);

                if (hasNrm)
                {
                    SysVec3 n = srcNrm[i];
                    gNorms[i] = new Vector3(n.X, n.Y, n.Z);
                }
                else
                {
                    gNorms[i] = Vector3.Up;
                }

                if (hasCol)
                {
                    SysVec4 c = srcCol[i];
                    gColors[i] = new Color(c.X, c.Y, c.Z, c.W);
                }
                else
                {
                    gColors[i] = new Color(0.56f, 0.74f, 0.86f, 1.0f);
                }
            }

            var gArrays = new Godot.Collections.Array();
            gArrays.Resize((int)Mesh.ArrayType.Max);
            gArrays[(int)Mesh.ArrayType.Vertex] = gVerts;
            gArrays[(int)Mesh.ArrayType.Normal] = gNorms;
            gArrays[(int)Mesh.ArrayType.Color] = gColors;
            gArrays[(int)Mesh.ArrayType.Index] = data.GlassIndices;

            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, gArrays);
            mesh.SurfaceSetName(surfaceIdx, "voxel_glass");
            mesh.SurfaceSetMaterial(surfaceIdx, GetGlassMaterial());
            surfaceIdx++;
        }

        return surfaceIdx > 0 ? mesh : null;
    }

    /// <summary>
    /// Efficiently updates or reuses child <see cref="CollisionShape3D"/> nodes with
    /// <see cref="BoxShape3D"/> shapes on <paramref name="body"/>.
    /// Strictly obeys the Jolt Physics zero-scale rule: never scales the body or collider shapes;
    /// always sets <see cref="BoxShape3D.Size"/> directly with <c>Scale = Vector3.One</c>.
    /// </summary>
    public static void RebuildBoxColliders(
        CollisionObject3D body,
        VoxelColliderBox[]? boxes,
        List<CollisionShape3D> pool)
    {
        if (body == null || !GodotObject.IsInstanceValid(body))
            return;

        ArgumentNullException.ThrowIfNull(pool);

        // Purge any freed/invalid references that may remain in the caller's pool
        for (int i = pool.Count - 1; i >= 0; i--)
        {
            if (pool[i] == null || !GodotObject.IsInstanceValid(pool[i]))
                pool.RemoveAt(i);
        }

        int needed = boxes?.Length ?? 0;

        for (int i = 0; i < needed; i++)
        {
            CollisionShape3D shapeNode;
            if (i < pool.Count)
            {
                shapeNode = pool[i];
                Node? parent = shapeNode.GetParent();
                if (parent != body)
                {
                    parent?.RemoveChild(shapeNode);
                    body.AddChild(shapeNode);
                }
            }
            else
            {
                shapeNode = new CollisionShape3D
                {
                    Name = $"VoxelBoxCol_{i}",
                    Shape = new BoxShape3D()
                };
                body.AddChild(shapeNode);
                pool.Add(shapeNode);
            }

            if (shapeNode.Shape is not BoxShape3D boxShape)
            {
                boxShape = new BoxShape3D();
                shapeNode.Shape = boxShape;
            }

            VoxelColliderBox b = boxes![i];
            boxShape.Size = new Vector3(
                MathF.Max(0.01f, b.SizeMeters.X),
                MathF.Max(0.01f, b.SizeMeters.Y),
                MathF.Max(0.01f, b.SizeMeters.Z));

            // STRICT JOLT RULE: Always unscaled Vector3.One; exact metric size lives on BoxShape3D.Size
            shapeNode.Position = new Vector3(b.CenterLocal.X, b.CenterLocal.Y, b.CenterLocal.Z);
            shapeNode.Rotation = Vector3.Zero;
            shapeNode.Scale = Vector3.One;
            shapeNode.Disabled = false;
        }

        // Disable unused pooled colliders for zero-allocation reuse, and trim surplus above MaxColliderBoxes
        int keepLimit = Math.Max(needed, VoxelGreedyMesher.MaxColliderBoxes);
        for (int i = pool.Count - 1; i >= needed; i--)
        {
            CollisionShape3D extra = pool[i];
            if (i >= keepLimit)
            {
                pool.RemoveAt(i);
                if (GodotObject.IsInstanceValid(extra))
                    extra.QueueFree();
            }
            else if (GodotObject.IsInstanceValid(extra))
            {
                extra.Disabled = true;
                extra.Position = Vector3.Zero;
                extra.Rotation = Vector3.Zero;
                extra.Scale = Vector3.One;
            }
        }
    }

    private static Shader? TryLoadShader(string resPath)
    {
        try
        {
            if (ResourceLoader.Exists(resPath))
            {
                var loaded = ResourceLoader.Load<Shader>(resPath);
                if (loaded != null && GodotObject.IsInstanceValid(loaded))
                    return loaded;
            }

            string globalPath = ProjectSettings.GlobalizePath(resPath);
            if (!string.IsNullOrEmpty(globalPath) && System.IO.File.Exists(globalPath))
            {
                string code = System.IO.File.ReadAllText(globalPath);
                if (!string.IsNullOrWhiteSpace(code))
                    return new Shader { Code = code };
            }
        }
        catch
        {
            // Fall back cleanly to StandardMaterial3D in headless/uninitialized environments
        }

        return null;
    }
}
