using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

public interface IDemolitionTool
{
    ToolKind Kind { get; }
    void OnActivated();
    void OnDeactivated();
    void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi);
    void Tick(float dt, Camera3D camera, bool pointerOverUi);
    void TickPhysics(float dt, Camera3D camera, bool pointerOverUi);
    void ClearActiveState();
}

public readonly struct RaycastHit
{
    public readonly Vector3 Position;
    public readonly Vector3 Normal;
    public readonly GodotObject? Collider;
    public readonly Rid ColliderRid;
    public readonly float Distance;

    public RaycastHit(Vector3 pos, Vector3 normal, GodotObject? collider, Rid rid, float distance)
    {
        Position = pos;
        Normal = normal;
        Collider = collider;
        ColliderRid = rid;
        Distance = distance;
    }
}

/// <summary>
/// Orthographic isometric camera raycasting and horizontal plane projection helpers.
/// </summary>
public static class ToolRaycastUtil
{
    private const float MaxRayLength = 600.0f;

    public static bool TryRaycast(
        Camera3D cam,
        Vector2 screenPos,
        uint collisionMask,
        out RaycastHit hit,
        Godot.Collections.Array<Rid>? exclude = null)
    {
        hit = default;
        var world = cam?.GetWorld3D();
        if (cam == null || world?.DirectSpaceState == null)
            return false;

        Vector3 from = cam.ProjectRayOrigin(screenPos);
        Vector3 dir = cam.ProjectRayNormal(screenPos);
        Vector3 to = from + dir * MaxRayLength;

        var query = exclude != null
            ? PhysicsRayQueryParameters3D.Create(from, to, collisionMask, exclude)
            : PhysicsRayQueryParameters3D.Create(from, to, collisionMask);

        var result = world.DirectSpaceState.IntersectRay(query);
        if (result.Count == 0)
            return false;

        Vector3 pos = (Vector3)result["position"];
        Vector3 norm = (Vector3)result["normal"];
        GodotObject? col = result.ContainsKey("collider") ? result["collider"].AsGodotObject() : null;
        Rid rid = result.ContainsKey("rid") ? result["rid"].AsRid() : default;

        hit = new RaycastHit(pos, norm, col, rid, from.DistanceTo(pos));
        return true;
    }

    public static bool TrySegmentRaycast(
        World3D? world,
        Vector3 from,
        Vector3 to,
        uint collisionMask,
        out RaycastHit hit,
        Godot.Collections.Array<Rid>? exclude = null)
    {
        hit = default;
        if (world?.DirectSpaceState == null)
            return false;

        var query = exclude != null
            ? PhysicsRayQueryParameters3D.Create(from, to, collisionMask, exclude)
            : PhysicsRayQueryParameters3D.Create(from, to, collisionMask);

        var result = world.DirectSpaceState.IntersectRay(query);
        if (result.Count == 0)
            return false;

        Vector3 pos = (Vector3)result["position"];
        Vector3 norm = (Vector3)result["normal"];
        GodotObject? col = result.ContainsKey("collider") ? result["collider"].AsGodotObject() : null;
        Rid rid = result.ContainsKey("rid") ? result["rid"].AsRid() : default;

        hit = new RaycastHit(pos, norm, col, rid, from.DistanceTo(pos));
        return true;
    }

    public static bool TryProjectToHorizontalPlane(Camera3D cam, Vector2 screenPos, float planeY, out Vector3 worldPoint)
    {
        worldPoint = Vector3.Zero;
        if (cam == null) return false;

        Vector3 origin = cam.ProjectRayOrigin(screenPos);
        Vector3 dir = cam.ProjectRayNormal(screenPos);
        if (MathF.Abs(dir.Y) < 0.0001f)
            return false;

        float t = (planeY - origin.Y) / dir.Y;
        if (t < 0f)
            return false;

        worldPoint = origin + dir * t;
        return true;
    }

    public static float GetFallbackPlaneY()
    {
        int slice = SandboxServices.Instance?.Camera?.ActiveSliceLayer ?? 999;
        return (slice >= 0 && slice < 100) ? slice * 2.0f : 0.0f;
    }

    /// <summary>
    /// Raycasts solid world under cursor, falling back cleanly to the active horizontal plane.
    /// </summary>
    public static bool TryAimWorldPoint(Camera3D cam, Vector2 screenPos, uint mask, out Vector3 pos, out Vector3 normal, out GodotObject? collider)
    {
        if (TryRaycast(cam, screenPos, mask, out RaycastHit hit))
        {
            pos = hit.Position;
            normal = hit.Normal;
            collider = hit.Collider;
            return true;
        }

        if (TryProjectToHorizontalPlane(cam, screenPos, GetFallbackPlaneY(), out Vector3 planePos))
        {
            pos = planePos;
            normal = Vector3.Up;
            collider = null;
            return true;
        }

        pos = Vector3.Zero;
        normal = Vector3.Up;
        collider = null;
        return false;
    }

    public static Basis BuildBasisFromUpNormal(Vector3 normal)
    {
        Vector3 up = normal.LengthSquared() > 0.001f ? normal.Normalized() : Vector3.Up;
        Vector3 refVec = MathF.Abs(up.Y) < 0.92f ? Vector3.Up : Vector3.Forward;
        Vector3 right = up.Cross(refVec).Normalized();
        Vector3 forward = right.Cross(up).Normalized();
        return new Basis(right, up, forward);
    }
}

/// <summary>
/// Clean, zero-empty-surface ImmediateMesh batcher for crisp architectural gizmos
/// (ballistic arcs, surface rings, drop shadows, tension tethers, water cones).
/// </summary>
public sealed class GizmoCanvas
{
    private readonly struct LineSeg
    {
        public readonly Vector3 A;
        public readonly Vector3 B;
        public readonly Color ColA;
        public readonly Color ColB;

        public LineSeg(Vector3 a, Vector3 b, Color ca, Color cb)
        {
            A = a; B = b; ColA = ca; ColB = cb;
        }
    }

    private readonly struct TriVerts
    {
        public readonly Vector3 A;
        public readonly Vector3 B;
        public readonly Vector3 C;
        public readonly Color Col;

        public TriVerts(Vector3 a, Vector3 b, Vector3 c, Color col)
        {
            A = a; B = b; C = c; Col = col;
        }
    }

    public MeshInstance3D Instance { get; }
    private readonly ImmediateMesh _mesh;
    private readonly List<LineSeg> _lines = new(256);
    private readonly List<TriVerts> _tris = new(64);

    public GizmoCanvas(string name, bool noDepthTest = false)
    {
        _mesh = new ImmediateMesh();
        var mat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NoDepthTest = noDepthTest,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        Instance = new MeshInstance3D
        {
            Name = name,
            Mesh = _mesh,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = Node.PhysicsInterpolationModeEnum.Off
        };
    }

    public void Clear()
    {
        _lines.Clear();
        _tris.Clear();
        _mesh.ClearSurfaces();
    }

    public void AddLine(Vector3 a, Vector3 b, Color color)
    {
        _lines.Add(new LineSeg(a, b, color, color));
    }

    public void AddGradientLine(Vector3 a, Vector3 b, Color colA, Color colB)
    {
        _lines.Add(new LineSeg(a, b, colA, colB));
    }

    public void AddDashedLine(Vector3 a, Vector3 b, float dashLen, float gapLen, Color color)
    {
        Vector3 delta = b - a;
        float total = delta.Length();
        if (total < 0.001f) return;
        Vector3 dir = delta / total;
        float step = MathF.Max(0.05f, dashLen + gapLen);

        for (float d = 0f; d < total; d += step)
        {
            float dEnd = MathF.Min(total, d + dashLen);
            _lines.Add(new LineSeg(a + dir * d, a + dir * dEnd, color, color));
        }
    }

    public void AddRing(Vector3 center, Vector3 normal, float radius, int segments, Color color, float offsetAlongNormal = 0.04f)
    {
        segments = Math.Clamp(segments, 8, 64);
        Basis b = ToolRaycastUtil.BuildBasisFromUpNormal(normal);
        Vector3 c = center + b.Y * offsetAlongNormal;

        for (int i = 0; i < segments; i++)
        {
            float a0 = (MathF.Tau * i) / segments;
            float a1 = (MathF.Tau * (i + 1)) / segments;
            Vector3 p0 = c + (b.X * MathF.Cos(a0) + b.Z * MathF.Sin(a0)) * radius;
            Vector3 p1 = c + (b.X * MathF.Cos(a1) + b.Z * MathF.Sin(a1)) * radius;
            _lines.Add(new LineSeg(p0, p1, color, color));
        }
    }

    public void AddCrosshair(Vector3 center, Vector3 normal, float radius, Color color, float offsetAlongNormal = 0.045f)
    {
        Basis b = ToolRaycastUtil.BuildBasisFromUpNormal(normal);
        Vector3 c = center + b.Y * offsetAlongNormal;
        _lines.Add(new LineSeg(c - b.X * radius, c + b.X * radius, color, color));
        _lines.Add(new LineSeg(c - b.Z * radius, c + b.Z * radius, color, color));
    }

    public void AddSquareOutline(Vector3 center, Vector3 normal, float halfWidth, float halfDepth, Color color, float offsetAlongNormal = 0.045f)
    {
        Basis b = ToolRaycastUtil.BuildBasisFromUpNormal(normal);
        Vector3 c = center + b.Y * offsetAlongNormal;
        Vector3 c0 = c + (-b.X * halfWidth - b.Z * halfDepth);
        Vector3 c1 = c + ( b.X * halfWidth - b.Z * halfDepth);
        Vector3 c2 = c + ( b.X * halfWidth + b.Z * halfDepth);
        Vector3 c3 = c + (-b.X * halfWidth + b.Z * halfDepth);

        _lines.Add(new LineSeg(c0, c1, color, color));
        _lines.Add(new LineSeg(c1, c2, color, color));
        _lines.Add(new LineSeg(c2, c3, color, color));
        _lines.Add(new LineSeg(c3, c0, color, color));
    }

    public void AddFilledQuad(Vector3 center, Vector3 normal, float halfWidth, float halfDepth, Color color, float offsetAlongNormal = 0.03f)
    {
        Basis b = ToolRaycastUtil.BuildBasisFromUpNormal(normal);
        Vector3 c = center + b.Y * offsetAlongNormal;
        Vector3 c0 = c + (-b.X * halfWidth - b.Z * halfDepth);
        Vector3 c1 = c + ( b.X * halfWidth - b.Z * halfDepth);
        Vector3 c2 = c + ( b.X * halfWidth + b.Z * halfDepth);
        Vector3 c3 = c + (-b.X * halfWidth + b.Z * halfDepth);

        _tris.Add(new TriVerts(c0, c1, c2, color));
        _tris.Add(new TriVerts(c0, c2, c3, color));
    }

    public void AddFilledDisc(Vector3 center, Vector3 normal, float radius, int segments, Color color, float offsetAlongNormal = 0.03f)
    {
        segments = Math.Clamp(segments, 8, 48);
        Basis b = ToolRaycastUtil.BuildBasisFromUpNormal(normal);
        Vector3 c = center + b.Y * offsetAlongNormal;

        for (int i = 0; i < segments; i++)
        {
            float a0 = (MathF.Tau * i) / segments;
            float a1 = (MathF.Tau * (i + 1)) / segments;
            Vector3 p0 = c + (b.X * MathF.Cos(a0) + b.Z * MathF.Sin(a0)) * radius;
            Vector3 p1 = c + (b.X * MathF.Cos(a1) + b.Z * MathF.Sin(a1)) * radius;
            _tris.Add(new TriVerts(c, p0, p1, color));
        }
    }

    public void Commit()
    {
        _mesh.ClearSurfaces();

        if (_tris.Count > 0)
        {
            _mesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
            foreach (var t in _tris)
            {
                _mesh.SurfaceSetColor(t.Col);
                _mesh.SurfaceAddVertex(t.A);
                _mesh.SurfaceSetColor(t.Col);
                _mesh.SurfaceAddVertex(t.B);
                _mesh.SurfaceSetColor(t.Col);
                _mesh.SurfaceAddVertex(t.C);
            }
            _mesh.SurfaceEnd();
        }

        if (_lines.Count > 0)
        {
            _mesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
            foreach (var l in _lines)
            {
                _mesh.SurfaceSetColor(l.ColA);
                _mesh.SurfaceAddVertex(l.A);
                _mesh.SurfaceSetColor(l.ColB);
                _mesh.SurfaceAddVertex(l.B);
            }
            _mesh.SurfaceEnd();
        }

        _lines.Clear();
        _tris.Clear();
    }
}
