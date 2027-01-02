using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Multi-Colored Voxel Balloon Tool (<see cref="ToolKind.Balloon"/>):
///  - Left-Click to tie a bright, glossy multi-colored voxel balloon to any car, truck, barrel, rubble chunk, or structure!
///  - Right-Click to tie a festive Bouquet of 5 Multi-Colored Balloons at once (instantly floats cars, barrels &amp; chunks!).
///  - Balloons apply real upward buoyancy pull: lifting cars, trucks &amp; rubble gently into the sky, and ripping chunks
///    straight off static buildings when 3+ balloons pull together!
///  - Press R while active to pop all balloons with colorful confetti bursts so floating objects crash back down.
/// </summary>
public partial class BalloonTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Balloon;

    private const int MaxActiveBalloons = 72;
    private const int StringSegments = 6;

    private sealed class ActiveVoxelBalloon
    {
        public RigidBody3D? Body;
        public Vector3 LocalOffset;
        public Vector3 StaticWorldPos;
        public bool IsStaticVoxel;
        public bool FreeFloating;

        public Vector3 HeadWorldPos;
        public Vector3 BouquetSpread;
        public float StringLength;
        public float PhaseSeed;
        public int ColorIndex;
        public Color Tint;

        public Node3D Root = null!;
        public MeshInstance3D BalloonMesh = null!;
        public MultiMeshInstance3D StringMesh = null!;

        public Vector3 ResolveAnchorWorldPos()
        {
            if (Body != null && GodotObject.IsInstanceValid(Body))
            {
                if (Body is VoxelIslandBody island && !island.IsActiveInWorld)
                {
                    Body = null;
                    FreeFloating = true;
                    return StaticWorldPos;
                }
                StaticWorldPos = Body.GlobalTransform * LocalOffset;
                return StaticWorldPos;
            }
            return StaticWorldPos;
        }
    }

    private readonly List<ActiveVoxelBalloon> _balloons = new();
    private readonly Dictionary<RigidBody3D, List<ActiveVoxelBalloon>> _bodyGroupsScratch = new();

    private GizmoCanvas _gizmo = null!;
    private ArrayMesh? _sharedBalloonMesh;
    private ArrayMesh? _sharedStringSegMesh;
    private StandardMaterial3D[]? _paletteMaterials;

    private bool _isActive;
    private float _simTime;
    private int _nextColorCursor;

    public int ActiveBalloonCount => _balloons.Count;

    public override void _Ready()
    {
        Name = "BalloonTool";
        ProcessMode = ProcessModeEnum.Always;
        _gizmo = new GizmoCanvas("BalloonToolGizmo");
        AddChild(_gizmo.Instance);
    }

    public void OnActivated()
    {
        _isActive = true;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _gizmo.Clear();
    }

    public void ClearAllBalloons()
    {
        _gizmo.Clear();
        for (int i = 0; i < _balloons.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_balloons[i].Root))
                _balloons[i].Root.QueueFree();
        }
        _balloons.Clear();
    }

    public int PopAllBalloons()
    {
        int popped = _balloons.Count;
        if (popped == 0)
            return 0;

        var fx = SandboxServices.Instance?.ElementalFire;
        Vector3 popCentroid = Vector3.Zero;
        for (int i = 0; i < _balloons.Count; i++)
        {
            ActiveVoxelBalloon b = _balloons[i];
            popCentroid += b.HeadWorldPos;
            if (fx != null)
            {
                fx.SpawnFractureDustParticles(
                    b.HeadWorldPos,
                    Vector3.Up,
                    b.Tint,
                    count: 10,
                    spreadRadius: 0.42f,
                    speedScale: 1.45f);
            }
            if (b.Body != null && GodotObject.IsInstanceValid(b.Body))
                b.Body.Sleeping = false;
            if (GodotObject.IsInstanceValid(b.Root))
                b.Root.QueueFree();
        }
        popCentroid /= popped;
        _balloons.Clear();

        SandboxServices.Instance?.NotifyStatusToast($"Balloons: Popped {popped} balloons!");
        SandboxServices.Instance?.Audio?.PlayBalloonPop(popCentroid);
        return popped;
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
            if (key.Keycode == Key.R && _balloons.Count > 0)
            {
                PopAllBalloons();
                GetViewport()?.SetInputAsHandled();
                return;
            }
        }

        if (pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Left || mb.ButtonIndex == MouseButton.Right)
            {
                if (!ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? collider))
                    return;

                int count = mb.ButtonIndex == MouseButton.Right ? 5 : 1;
                int attached = AttachBalloonsAt(hitPos, hitNormal, collider as Node, count);
                if (attached > 0)
                {
                    string msg = count > 1
                        ? $"Balloons: Tied 5-balloon bouquet ({_balloons.Count} active) · R pops all!"
                        : $"Balloons: Tied colorful voxel balloon ({_balloons.Count} active) · RMB 5-pack · R pops all";
                    SandboxServices.Instance?.NotifyStatusToast(msg);
                    SandboxServices.Instance?.Audio?.PlayUiClick(count > 1 ? 1.36f : 1.22f);
                    GetViewport()?.SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi || (SandboxServices.Instance?.SuppressToolHoverPreviews ?? false))
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out _, out _))
        {
            _gizmo.Clear();
            return;
        }

        DrawBalloonAimGizmo(aimPos);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        // Active balloons are stepped globally in TickActiveBalloonsPhysics so they keep floating under any tool!
    }

    /// <summary>
    /// Steps every active voxel balloon's upward buoyancy lift on attached dynamic bodies,
    /// static anchor checks, gentle wind sway, and string/head transforms.
    /// </summary>
    public void TickActiveBalloonsPhysics(float dt)
    {
        if (_balloons.Count == 0)
            return;

        if ((SandboxServices.Instance?.IsPaused ?? false) || (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false))
            return;

        float simDt = MathF.Min(dt, 1.0f / 24.0f);
        _simTime += simDt;
        var voxel = SandboxServices.Instance?.Structural as IVoxelSandboxEngine;

        _bodyGroupsScratch.Clear();

        for (int i = _balloons.Count - 1; i >= 0; i--)
        {
            ActiveVoxelBalloon b = _balloons[i];
            if (!GodotObject.IsInstanceValid(b.Root))
            {
                _balloons.RemoveAt(i);
                continue;
            }

            // Free-floating balloons drift gently up into the sky & clean up above 36m
            if (b.FreeFloating)
            {
                b.StaticWorldPos += new Vector3(
                    MathF.Sin(_simTime * 1.4f + b.PhaseSeed) * 0.45f * simDt,
                    3.8f * simDt,
                    MathF.Cos(_simTime * 1.2f + b.PhaseSeed) * 0.45f * simDt);
                b.HeadWorldPos = b.StaticWorldPos + new Vector3(0f, b.StringLength, 0f);
                SyncBalloonVisuals(b, b.StaticWorldPos);

                if (b.HeadWorldPos.Y > 36.0f)
                {
                    b.Root.QueueFree();
                    _balloons.RemoveAt(i);
                }
                continue;
            }

            // Check static voxel integrity (if wall/roof destroyed, balloon floats free!)
            if (b.Body == null && b.IsStaticVoxel && voxel != null && !IsStaticStillSolid(b.StaticWorldPos, voxel))
            {
                b.FreeFloating = true;
                continue;
            }

            Vector3 anchor = b.ResolveAnchorWorldPos();
            if (b.FreeFloating)
                continue;

            if (b.Body != null && GodotObject.IsInstanceValid(b.Body))
            {
                if (!_bodyGroupsScratch.TryGetValue(b.Body, out List<ActiveVoxelBalloon>? list))
                {
                    list = new List<ActiveVoxelBalloon>(6);
                    _bodyGroupsScratch[b.Body] = list;
                }
                list.Add(b);
            }

            // Update buoyant floating balloon head position with gentle sway & exact string tether
            NumVec3 nextHead = BalloonMath.StepBalloonHeadPosition(
                ToNum(b.HeadWorldPos),
                ToNum(anchor),
                ToNum(b.BouquetSpread),
                b.StringLength,
                _simTime,
                b.PhaseSeed,
                simDt);
            b.HeadWorldPos = ToGd(nextHead);
            SyncBalloonVisuals(b, anchor);
        }

        // Apply combined real upward buoyancy pull per attached RigidBody3D!
        foreach (var kv in _bodyGroupsScratch)
        {
            RigidBody3D body = kv.Key;
            List<ActiveVoxelBalloon> group = kv.Value;
            if (!GodotObject.IsInstanceValid(body) || group.Count == 0)
                continue;

            float upAccel = BalloonMath.ComputeUpwardLiftAccelMps2(
                group.Count,
                body.Mass,
                body.GlobalPosition.Y,
                body.LinearVelocity.Y);

            if (upAccel > 0.05f)
            {
                body.Sleeping = false;
                Vector3 vel = body.LinearVelocity;
                vel.Y += upAccel * simDt;
                // Gentle aerodynamic horizontal damping while floating in the sky so cars/chunks don't spin wildly
                if (body.GlobalPosition.Y > 1.4f)
                {
                    vel.X *= MathF.Exp(-0.85f * simDt);
                    vel.Z *= MathF.Exp(-0.85f * simDt);
                    body.AngularVelocity *= MathF.Exp(-2.2f * simDt);
                }
                body.LinearVelocity = vel;

                // Subtle off-center lifting torque from average attachment point (so balloons tied to hood tilt hood up!)
                Vector3 avgAttach = Vector3.Zero;
                for (int k = 0; k < group.Count; k++)
                    avgAttach += group[k].ResolveAnchorWorldPos();
                avgAttach /= group.Count;

                Vector3 lever = avgAttach - body.GlobalPosition;
                Vector3 torqueImpulse = lever.Cross(Vector3.Up * (upAccel * simDt * 0.14f));
                body.AngularVelocity += torqueImpulse;
            }
        }
    }

    // =========================================================================
    // Public Scripted Showcase API
    // =========================================================================

    public int ScriptedAttachBalloons(Vector3 worldPos, int count = 1, RigidBody3D? explicitBody = null)
    {
        return AttachBalloonsAt(worldPos, Vector3.Up, explicitBody, count);
    }

    // =========================================================================
    // Internals
    // =========================================================================

    private int AttachBalloonsAt(Vector3 hitPos, Vector3 hitNormal, Node? collider, int count)
    {
        EnsureSharedVisuals();

        RigidBody3D? targetBody = ResolveDynamicBody(collider);
        var voxel = SandboxServices.Instance?.Structural as IVoxelSandboxEngine;

        // 1. If clicking a stamped vehicle, wake it into a live dynamic VoxelIslandBody so balloons lift cars & trucks!
        if (targetBody == null && voxel != null &&
            voxel.TryDetectVehicleAt(hitPos, hitNormal, collider, out _, out _, out _))
        {
            targetBody = voxel.TryAcquireDrivableVehicle(hitPos, hitNormal, collider, out _);
        }

        bool isStaticTarget = targetBody == null && hitPos.Y > 0.16f;

        // 2. If attaching balloons to a static building/mini-house and total nearby balloons >= 3,
        //    rip a cohesive chunk right off the structure so the colorful balloons carry it up into the sky!
        if (isStaticTarget && voxel != null)
        {
            int existingNear = CountStaticBalloonsNear(hitPos, radiusMeters: 2.2f);
            if (existingNear + count >= BalloonMath.StaticRipBalloonThreshold)
            {
                RigidBody3D? ripped = voxel.RipVoxelClusterAt(
                    hitPos,
                    hitNormal.LengthSquared() > 1e-4f ? hitNormal : Vector3.Up,
                    Vector3.Up * 3.8f,
                    radiusMeters: 1.25f);
                if (ripped != null && GodotObject.IsInstanceValid(ripped))
                {
                    targetBody = ripped;
                    isStaticTarget = false;
                    RebindNearbyStaticBalloonsToBody(hitPos, radiusMeters: 2.4f, ripped);
                }
            }
        }

        int existingOnBody = targetBody != null ? CountBalloonsOnBody(targetBody) : CountStaticBalloonsNear(hitPos, 2.2f);
        int spawned = 0;

        for (int i = 0; i < count; i++)
        {
            while (_balloons.Count >= MaxActiveBalloons)
            {
                if (GodotObject.IsInstanceValid(_balloons[0].Root))
                    _balloons[0].Root.QueueFree();
                _balloons.RemoveAt(0);
            }

            int slot = existingOnBody + i;
            int colorIdx = (_nextColorCursor++) % BalloonMath.Palette.Length;
            var pal = BalloonMath.GetColor(colorIdx);
            Color tint = new(pal.R, pal.G, pal.B, 1.0f);

            float strLen = BalloonMath.ComputeStringLength(slot);
            NumVec3 spreadNum = BalloonMath.ComputeBouquetSpreadOffset(slot, radiusMeters: 0.72f);
            Vector3 spread = ToGd(spreadNum);

            Vector3 anchorWorld = hitPos + hitNormal * 0.05f;
            Vector3 startHead = anchorWorld + new Vector3(spread.X * 0.5f, MathF.Min(1.4f, strLen * 0.55f), spread.Z * 0.5f);

            var root = new Node3D { Name = $"VoxelBalloon_{pal.Name}_{_nextColorCursor}" };
            AddChild(root);

            var balloonMesh = new MeshInstance3D
            {
                Name = "BalloonVoxelBody",
                Mesh = _sharedBalloonMesh,
                MaterialOverride = _paletteMaterials![colorIdx],
                Position = startHead,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On
            };
            root.AddChild(balloonMesh);

            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                InstanceCount = StringSegments,
                Mesh = _sharedStringSegMesh
            };
            var stringInst = new MultiMeshInstance3D
            {
                Name = "BalloonVoxelString",
                Multimesh = mm,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            root.AddChild(stringInst);

            var b = new ActiveVoxelBalloon
            {
                Body = targetBody,
                LocalOffset = targetBody != null ? targetBody.ToLocal(anchorWorld) : Vector3.Zero,
                StaticWorldPos = anchorWorld,
                IsStaticVoxel = isStaticTarget,
                HeadWorldPos = startHead,
                BouquetSpread = spread,
                StringLength = strLen,
                PhaseSeed = _nextColorCursor * 1.73f,
                ColorIndex = colorIdx,
                Tint = tint,
                Root = root,
                BalloonMesh = balloonMesh,
                StringMesh = stringInst
            };

            SyncBalloonVisuals(b, anchorWorld);
            _balloons.Add(b);
            spawned++;
        }

        return spawned;
    }

    private int CountBalloonsOnBody(RigidBody3D body)
    {
        int n = 0;
        for (int i = 0; i < _balloons.Count; i++)
            if (ReferenceEquals(_balloons[i].Body, body))
                n++;
        return n;
    }

    private int CountStaticBalloonsNear(Vector3 pos, float radiusMeters)
    {
        float r2 = radiusMeters * radiusMeters;
        int n = 0;
        for (int i = 0; i < _balloons.Count; i++)
            if (_balloons[i].Body == null && !_balloons[i].FreeFloating &&
                _balloons[i].StaticWorldPos.DistanceSquaredTo(pos) <= r2)
                n++;
        return n;
    }

    private void RebindNearbyStaticBalloonsToBody(Vector3 pos, float radiusMeters, RigidBody3D newBody)
    {
        float r2 = radiusMeters * radiusMeters;
        for (int i = 0; i < _balloons.Count; i++)
        {
            ActiveVoxelBalloon b = _balloons[i];
            if (b.Body == null && !b.FreeFloating && b.StaticWorldPos.DistanceSquaredTo(pos) <= r2)
            {
                b.Body = newBody;
                b.LocalOffset = newBody.ToLocal(b.StaticWorldPos);
                b.IsStaticVoxel = false;
            }
        }
    }

    private static bool IsStaticStillSolid(Vector3 p, IVoxelSandboxEngine voxel)
    {
        return voxel.IsStaticVoxelSolidAt(p) ||
               voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, -0.20f, 0f)) ||
               voxel.IsStaticVoxelSolidAt(p + new Vector3(0.20f, 0f, 0f)) ||
               voxel.IsStaticVoxelSolidAt(p + new Vector3(-0.20f, 0f, 0f)) ||
               voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, 0f, 0.20f)) ||
               voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, 0f, -0.20f));
    }

    private static RigidBody3D? ResolveDynamicBody(Node? node)
    {
        Node? cur = node;
        while (cur != null)
        {
            if (cur is DestructionSandbox.Voxel.VoxelIslandBody island && island.IsSettledStaticFreeze)
            {
                island.WakeFromSettledFreeze();
                return island;
            }
            if (cur is RigidBody3D rb && !rb.Freeze)
                return rb;
            cur = cur.GetParent();
        }
        return null;
    }

    private void SyncBalloonVisuals(ActiveVoxelBalloon b, Vector3 anchor)
    {
        Vector3 head = b.HeadWorldPos;
        Vector3 delta = head - anchor;
        float dist = delta.Length();

        // Gently tilt the balloon along its string tension vector so it looks buoyant & alive!
        Vector3 upDir = dist > 0.05f ? delta / dist : Vector3.Up;
        Vector3 tiltAxis = Vector3.Up.Cross(upDir);
        Basis headBasis = Basis.Identity;
        if (tiltAxis.LengthSquared() > 1e-5f)
        {
            float angle = Math.Clamp(MathF.Asin(Math.Clamp(tiltAxis.Length(), 0f, 1f)), 0f, 0.42f);
            headBasis = new Basis(tiltAxis.Normalized(), angle);
        }
        b.BalloonMesh.GlobalTransform = new Transform3D(headBasis, head);

        // Sync 6-segment thin voxel string with subtle organic S-curve from anchor -> balloon knot!
        MultiMesh? mm = b.StringMesh.Multimesh;
        if (mm == null) return;

        Vector3 prev = anchor;
        for (int i = 1; i <= StringSegments; i++)
        {
            float t = i / (float)StringSegments;
            Vector3 p = anchor.Lerp(head, t);
            // Tiny gentle string curve mid-span
            float bow = MathF.Sin(t * MathF.PI) * 0.08f;
            p.X += MathF.Sin(_simTime * 2.1f + b.PhaseSeed + t * 2.0f) * bow;
            p.Z += MathF.Cos(_simTime * 1.7f + b.PhaseSeed + t * 2.0f) * bow;

            Vector3 seg = p - prev;
            float segLen = seg.Length();
            if (segLen < 1e-4f)
            {
                mm.SetInstanceTransform(i - 1, new Transform3D(Basis.Identity.Scaled(Vector3.One * 0.001f), prev));
            }
            else
            {
                Vector3 dir = seg / segLen;
                Vector3 up = MathF.Abs(dir.Y) > 0.94f ? Vector3.Right : Vector3.Up;
                Basis rot = Basis.LookingAt(dir, up) * Basis.FromScale(new Vector3(1f, 1f, segLen * 1.04f));
                mm.SetInstanceTransform(i - 1, new Transform3D(rot, (prev + p) * 0.5f));
            }
            prev = p;
        }
    }

    // =========================================================================
    // Procedural Chunky Multi-Voxel Balloon & String Meshes
    // =========================================================================

    private void EnsureSharedVisuals()
    {
        if (_sharedBalloonMesh == null)
            _sharedBalloonMesh = BuildVoxelClassicBalloonMesh();
        if (_sharedStringSegMesh == null)
            _sharedStringSegMesh = BuildVoxelStringSegMesh();
        if (_paletteMaterials == null)
        {
            _paletteMaterials = new StandardMaterial3D[BalloonMath.Palette.Length];
            for (int i = 0; i < BalloonMath.Palette.Length; i++)
            {
                var c = BalloonMath.Palette[i];
                _paletteMaterials[i] = new StandardMaterial3D
                {
                    VertexColorUseAsAlbedo = false,
                    AlbedoColor = new Color(c.R, c.G, c.B, 1.0f),
                    Roughness = 0.42f,
                    Metallic = 0.0f,
                    MetallicSpecular = 0.35f
                };
            }
        }
    }

    /// <summary>
    /// Builds a 100% pure micro-voxel classic teardrop/pear balloon (pinched voxel tie-knot at Y=0 -> plump voxel dome)
    /// by emitting only exposed exterior voxel faces with crisp flat voxel normals so each balloon is 100% voxel-built
    /// in ONE rich solid color with clean natural sunlight shading!
    /// </summary>
    private static ArrayMesh BuildVoxelClassicBalloonMesh()
    {
        bool[,,] grid = BalloonMath.GenerateVoxelBalloonGrid(out int sx, out int sy, out int sz, out _);
        float v = BalloonMath.VoxelBalloonCellSize;
        float halfX = sx * 0.5f * v;
        float halfZ = sz * 0.5f * v;

        bool IsSolid(int x, int y, int z) =>
            x >= 0 && x < sx && y >= 0 && y < sy && z >= 0 && z < sz && grid[x, y, z];

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        for (int y = 0; y < sy; y++)
        {
            float y0 = y * v;
            float y1 = y0 + v;
            for (int z = 0; z < sz; z++)
            {
                float z0 = z * v - halfZ;
                float z1 = z0 + v;
                for (int x = 0; x < sx; x++)
                {
                    if (!grid[x, y, z]) continue;
                    float x0 = x * v - halfX;
                    float x1 = x0 + v;

                    Vector3 p000 = new(x0, y0, z0);
                    Vector3 p100 = new(x1, y0, z0);
                    Vector3 p110 = new(x1, y1, z0);
                    Vector3 p010 = new(x0, y1, z0);
                    Vector3 p001 = new(x0, y0, z1);
                    Vector3 p101 = new(x1, y0, z1);
                    Vector3 p111 = new(x1, y1, z1);
                    Vector3 p011 = new(x0, y1, z1);

                    // Emit only exposed exterior voxel faces with crisp Godot 4 CW outward winding
                    if (!IsSolid(x, y, z + 1)) AddQuad(st, p001, p101, p111, p011, Colors.White); // +Z
                    if (!IsSolid(x, y, z - 1)) AddQuad(st, p100, p000, p010, p110, Colors.White); // -Z
                    if (!IsSolid(x, y + 1, z)) AddQuad(st, p010, p011, p111, p110, Colors.White); // +Y
                    if (!IsSolid(x, y - 1, z)) AddQuad(st, p001, p000, p100, p101, Colors.White); // -Y
                    if (!IsSolid(x + 1, y, z)) AddQuad(st, p101, p100, p110, p111, Colors.White); // +X
                    if (!IsSolid(x - 1, y, z)) AddQuad(st, p000, p001, p011, p010, Colors.White); // -X
                }
            }
        }

        st.GenerateNormals();
        return st.Commit();
    }

    private static ArrayMesh BuildVoxelStringSegMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        AddBox(st, Vector3.Zero, new Vector3(0.044f, 0.044f, 1.0f), new Color(0.95f, 0.94f, 0.91f));
        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.85f
        });
        return mesh;
    }

    private static void AddBox(SurfaceTool st, Vector3 center, Vector3 size, Color col)
    {
        Vector3 h = size * 0.5f;
        Vector3 p000 = center + new Vector3(-h.X, -h.Y, -h.Z);
        Vector3 p100 = center + new Vector3( h.X, -h.Y, -h.Z);
        Vector3 p110 = center + new Vector3( h.X,  h.Y, -h.Z);
        Vector3 p010 = center + new Vector3(-h.X,  h.Y, -h.Z);
        Vector3 p001 = center + new Vector3(-h.X, -h.Y,  h.Z);
        Vector3 p101 = center + new Vector3( h.X, -h.Y,  h.Z);
        Vector3 p111 = center + new Vector3( h.X,  h.Y,  h.Z);
        Vector3 p011 = center + new Vector3(-h.X,  h.Y,  h.Z);

        AddQuad(st, p001, p101, p111, p011, col);
        AddQuad(st, p100, p000, p010, p110, col);
        AddQuad(st, p010, p011, p111, p110, col * 1.08f);
        AddQuad(st, p001, p000, p100, p101, col * 0.82f);
        AddQuad(st, p101, p100, p110, p111, col * 0.94f);
        AddQuad(st, p000, p001, p011, p010, col * 0.90f);
    }

    private static void AddQuad(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color col)
    {
        // Godot 4 CW front-face winding so normals point outward
        st.SetColor(col); st.AddVertex(a);
        st.SetColor(col); st.AddVertex(c);
        st.SetColor(col); st.AddVertex(b);
        st.SetColor(col); st.AddVertex(a);
        st.SetColor(col); st.AddVertex(d);
        st.SetColor(col); st.AddVertex(c);
    }

    private void DrawBalloonAimGizmo(Vector3 p)
    {
        _gizmo.Clear();
        var pal = BalloonMath.GetColor(_nextColorCursor);
        Color col = new(pal.R, pal.G, pal.B, 0.92f);
        const int segs = 20;
        const float r = 0.28f;
        for (int i = 0; i < segs; i++)
        {
            float a0 = (i / (float)segs) * MathF.Tau;
            float a1 = ((i + 1) / (float)segs) * MathF.Tau;
            _gizmo.AddLine(
                p + new Vector3(MathF.Cos(a0) * r, 0.04f, MathF.Sin(a0) * r),
                p + new Vector3(MathF.Cos(a1) * r, 0.04f, MathF.Sin(a1) * r),
                col);
        }
        // Subtle upward lift indicator line
        _gizmo.AddLine(p, p + Vector3.Up * 1.4f, col);
        _gizmo.Commit();
    }

    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
}
