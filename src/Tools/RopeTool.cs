using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Structural;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Voxel Rope Tool (<see cref="ToolKind.Rope"/>):
///  - Click Point A then Click Point B on any building wall, rubble chunk, barrel, car, truck, or ground.
///  - Spawns a thick, solid-colored multi-limb voxel rope whose discrete voxel limb count scales automatically
///    with the distance between the two points (3..32 limbs).
///  - Full 3D collision: rope limbs drape over static walls/roofs/blocks AND carry live unscaled Jolt box colliders
///    so barrels, anvils, rubble, and vehicles physically collide with &amp; snag on stretched ropes!
///  - Full two-way rigidbody physics coupling: tethered cars can tow rubble/other vehicles, hanging slabs
///    swing like real pendulums, and destroying a static wall anchor releases that rope end under gravity!
///  - Right-Click cancels pending Point A or snips the nearest rope · R cuts all ropes.
/// </summary>
public partial class RopeTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Rope;

    private const int MaxActiveRopes = 28;
    private const float RopeThicknessMeters = 0.26f;

    private sealed class RopeEndpoint
    {
        public RigidBody3D? Body;
        public Vector3 LocalOffset;
        public Vector3 StaticWorldPos;
        public bool IsStaticVoxel;
        public bool Detached;

        public Vector3 ResolveWorldPos()
        {
            if (Body != null && GodotObject.IsInstanceValid(Body))
            {
                if (Body is VoxelIslandBody island && !island.IsActiveInWorld)
                {
                    Detached = true;
                    Body = null;
                    return StaticWorldPos;
                }
                StaticWorldPos = Body.GlobalTransform * LocalOffset;
                return StaticWorldPos;
            }
            return StaticWorldPos;
        }
    }

    private sealed class ActiveVoxelRope
    {
        public RopeEndpoint EndA = null!;
        public RopeEndpoint EndB = null!;
        public RopeMath.VoxelRopeChain Chain = null!;
        public Node3D Root = null!;
        public MultiMeshInstance3D LimbsMesh = null!;
        public MeshInstance3D KnotA = null!;
        public MeshInstance3D KnotB = null!;
        public AnimatableBody3D[] LimbColliders = Array.Empty<AnimatableBody3D>();
    }

    private readonly List<ActiveVoxelRope> _activeRopes = new();
    private GizmoCanvas _gizmo = null!;
    private ArrayMesh? _sharedLimbMesh;
    private ArrayMesh? _sharedKnotMesh;

    private bool _isActive;
    private float _pulseTime;
    private bool _hasPendingA;
    private RopeEndpoint? _pendingA;

    // Scripted preview for automated showcase
    private bool _scriptedPreviewActive;
    private Vector3 _scriptedPreviewA;
    private Vector3 _scriptedPreviewB;

    public bool IsScriptedOverride => _scriptedPreviewActive;
    public int ActiveRopeCount => _activeRopes.Count;

    public override void _Ready()
    {
        Name = "RopeTool";
        ProcessMode = ProcessModeEnum.Always;
        _gizmo = new GizmoCanvas("RopeToolGizmo");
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
        _hasPendingA = false;
        _pendingA = null;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _hasPendingA = false;
        _pendingA = null;
        _scriptedPreviewActive = false;
        _gizmo.Clear();
    }

    public void ClearAllRopes()
    {
        ClearActiveState();
        for (int i = 0; i < _activeRopes.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_activeRopes[i].Root))
                _activeRopes[i].Root.QueueFree();
        }
        _activeRopes.Clear();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
            if (key.Keycode == Key.R && _activeRopes.Count > 0)
            {
                int n = _activeRopes.Count;
                ClearAllRopes();
                SandboxServices.Instance?.NotifyStatusToast($"Rope: Cut all {n} voxel ropes");
                SandboxServices.Instance?.Audio?.PlayUiClick(0.86f);
                GetViewport()?.SetInputAsHandled();
                return;
            }
            if (key.Keycode == Key.Escape && _hasPendingA)
            {
                _hasPendingA = false;
                _pendingA = null;
                _gizmo.Clear();
                GetViewport()?.SetInputAsHandled();
                return;
            }
        }

        if (pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Right)
            {
                if (_hasPendingA)
                {
                    _hasPendingA = false;
                    _pendingA = null;
                    _gizmo.Clear();
                    SandboxServices.Instance?.NotifyStatusToast("Rope: Cleared first anchor");
                    SandboxServices.Instance?.Audio?.PlayUiClick(0.88f);
                    GetViewport()?.SetInputAsHandled();
                    return;
                }

                if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 cutPos, out _, out _) &&
                    TryCutNearestRope(cutPos, maxDistMeters: 2.6f))
                {
                    GetViewport()?.SetInputAsHandled();
                    return;
                }
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (!ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? collider))
                    return;

                RopeEndpoint ep = CreateEndpointAt(hitPos, hitNormal, collider as Node);
                if (!_hasPendingA)
                {
                    _pendingA = ep;
                    _hasPendingA = true;
                    SandboxServices.Instance?.NotifyStatusToast("Rope: Anchor 1 set — Left-click a second point to tie voxel rope (RMB cancel)");
                    SandboxServices.Instance?.Audio?.PlayUiClick(1.18f);
                    GetViewport()?.SetInputAsHandled();
                }
                else
                {
                    RopeEndpoint a = _pendingA!;
                    _hasPendingA = false;
                    _pendingA = null;
                    _gizmo.Clear();

                    Vector3 wa = a.ResolveWorldPos();
                    Vector3 wb = ep.ResolveWorldPos();
                    if (wa.DistanceTo(wb) < 0.35f)
                    {
                        SandboxServices.Instance?.NotifyStatusToast("Rope: Click two points further apart!");
                        SandboxServices.Instance?.Audio?.PlayUiClick(0.75f);
                        return;
                    }

                    int limbs = SpawnVoxelRope(a, ep);
                    SandboxServices.Instance?.NotifyStatusToast($"Rope: Tied {limbs}-limb voxel rope ({wa.DistanceTo(wb):F1}m) · RMB snips nearest · R cuts all");
                    SandboxServices.Instance?.Audio?.PlayUiClick(1.32f);
                    GetViewport()?.SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        _pulseTime += dt;

        if (_scriptedPreviewActive)
        {
            DrawRopePreview(_scriptedPreviewA, _scriptedPreviewB);
            return;
        }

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

        if (_hasPendingA && _pendingA != null)
        {
            DrawRopePreview(_pendingA.ResolveWorldPos(), aimPos);
        }
        else
        {
            DrawSingleAnchorCursor(aimPos);
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        // Active ropes are ticked globally in TickActiveRopesPhysics so ropes stay live under any tool!
    }

    /// <summary>
    /// Steps every active voxel rope's multi-limb Verlet chain (with static-voxel obstacle collision),
    /// two-way rigidbody tension impulses, static voxel anchor integrity checks, live Jolt limb colliders,
    /// and MultiMesh limb transforms. Called unconditionally from ToolController.
    /// </summary>
    public void TickActiveRopesPhysics(float dt)
    {
        if (_activeRopes.Count == 0)
            return;

        if ((SandboxServices.Instance?.IsPaused ?? false) || (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false))
            return;

        float simDt = MathF.Min(dt, 1.0f / 24.0f);
        var voxel = SandboxServices.Instance?.Structural as IVoxelSandboxEngine;
        Func<NumVec3, NumVec3>? solidResolver = voxel != null
            ? (p) => ResolveStaticVoxelRopeCollision(p, voxel)
            : null;

        for (int r = _activeRopes.Count - 1; r >= 0; r--)
        {
            ActiveVoxelRope rope = _activeRopes[r];
            if (!GodotObject.IsInstanceValid(rope.Root))
            {
                _activeRopes.RemoveAt(r);
                continue;
            }

            // 1. Validate static voxel anchors — if blown away, detach that end so the rope whips/drops!
            CheckStaticAnchorIntegrity(rope.EndA, voxel);
            CheckStaticAnchorIntegrity(rope.EndB, voxel);

            Vector3 wa = rope.EndA.Detached ? ToGd(rope.Chain.Nodes[0]) : rope.EndA.ResolveWorldPos();
            Vector3 wb = rope.EndB.Detached ? ToGd(rope.Chain.Nodes[^1]) : rope.EndB.ResolveWorldPos();

            // 2. Two-way taut rigidbody tension coupling between Endpoint A & Endpoint B!
            if (!rope.EndA.Detached && !rope.EndB.Detached)
            {
                ApplyTwoWayEndpointConstraint(rope.EndA, rope.EndB, wa, wb, rope.Chain.TotalRestLength, simDt);
                wa = rope.EndA.ResolveWorldPos();
                wb = rope.EndB.ResolveWorldPos();
            }

            // 3. Step multi-limb Verlet + PBD constraint chain WITH static-voxel obstacle collision!
            rope.Chain.StepVerlet(
                simDt,
                ToNum(wa),
                pinA: !rope.EndA.Detached,
                ToNum(wb),
                pinB: !rope.EndB.Detached,
                floorY: RopeMath.RopeRadiusMeters,
                solverIterations: 12,
                resolveSolidCollision: solidResolver);

            // 4. Sync chunky solid-color voxel rope limb MultiMesh transforms, Jolt colliders & anchor knots!
            SyncRopeVisualsAndColliders(rope);
        }
    }

    // =========================================================================
    // Public Scripted Showcase API
    // =========================================================================

    public int ScriptedCreateRope(Vector3 worldA, Vector3 worldB)
    {
        RopeEndpoint epA = CreateEndpointAt(worldA, Vector3.Up, null);
        RopeEndpoint epB = CreateEndpointAt(worldB, Vector3.Up, null);
        return SpawnVoxelRope(epA, epB);
    }

    public int ScriptedCreateRopeOnBodies(RigidBody3D? bodyA, Vector3 worldA, RigidBody3D? bodyB, Vector3 worldB)
    {
        RopeEndpoint epA = bodyA != null && GodotObject.IsInstanceValid(bodyA)
            ? new RopeEndpoint { Body = bodyA, LocalOffset = bodyA.ToLocal(worldA), StaticWorldPos = worldA }
            : CreateEndpointAt(worldA, Vector3.Up, null);
        RopeEndpoint epB = bodyB != null && GodotObject.IsInstanceValid(bodyB)
            ? new RopeEndpoint { Body = bodyB, LocalOffset = bodyB.ToLocal(worldB), StaticWorldPos = worldB }
            : CreateEndpointAt(worldB, Vector3.Up, null);
        return SpawnVoxelRope(epA, epB);
    }

    public void SetScriptedPreview(Vector3 anchorA, Vector3 aimB)
    {
        _scriptedPreviewActive = true;
        _scriptedPreviewA = anchorA;
        _scriptedPreviewB = aimB;
    }

    public void ClearScriptedPreview()
    {
        _scriptedPreviewActive = false;
        _gizmo.Clear();
    }

    // =========================================================================
    // Internals
    // =========================================================================

    private static NumVec3 ResolveStaticVoxelRopeCollision(NumVec3 nodePos, IVoxelSandboxEngine voxel)
    {
        const float r = RopeMath.RopeRadiusMeters;
        Vector3 p = new(nodePos.X, nodePos.Y, nodePos.Z);

        // Quick reject: if center and cardinal radius probes are all air, no collision!
        bool hitCenter = voxel.IsStaticVoxelSolidAt(p);
        bool hitDown   = voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, -r, 0f));
        bool hitUp     = voxel.IsStaticVoxelSolidAt(p + new Vector3(0f,  r, 0f));
        bool hitPosX   = voxel.IsStaticVoxelSolidAt(p + new Vector3( r, 0f, 0f));
        bool hitNegX   = voxel.IsStaticVoxelSolidAt(p + new Vector3(-r, 0f, 0f));
        bool hitPosZ   = voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, 0f,  r));
        bool hitNegZ   = voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, 0f, -r));

        if (!hitCenter && !hitDown && !hitUp && !hitPosX && !hitNegX && !hitPosZ && !hitNegZ)
            return nodePos;

        // If resting on top of a roof/wall/ledge, push gently upward onto the surface
        if (hitDown && !hitUp)
        {
            p.Y += 0.14f;
            if (!voxel.IsStaticVoxelSolidAt(p))
                return ToNum(p);
        }

        // Push outward along whichever cardinal direction is open so rope drapes over roofs & walls cleanly!
        Vector3 push = Vector3.Zero;
        if (hitDown && !hitUp) push.Y += 1f;
        else if (hitUp && !hitDown) push.Y -= 1f;
        if (hitNegX && !hitPosX) push.X += 1f;
        else if (hitPosX && !hitNegX) push.X -= 1f;
        if (hitNegZ && !hitPosZ) push.Z += 1f;
        else if (hitPosZ && !hitNegZ) push.Z -= 1f;

        if (push.LengthSquared() < 1e-4f)
            push = Vector3.Up;
        else
            push = push.Normalized();

        for (int step = 1; step <= 4; step++)
        {
            Vector3 cand = new Vector3(nodePos.X, nodePos.Y, nodePos.Z) + push * (step * 0.125f);
            if (!voxel.IsStaticVoxelSolidAt(cand))
                return ToNum(cand);
        }

        return ToNum(new Vector3(nodePos.X, nodePos.Y, nodePos.Z) + push * 0.25f);
    }

    private RopeEndpoint CreateEndpointAt(Vector3 hitPos, Vector3 hitNormal, Node? collider)
    {
        // 1. If clicking a stamped vehicle, wake it into a live VoxelIslandBody so ropes can pull/tow it!
        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel &&
            voxel.TryDetectVehicleAt(hitPos, hitNormal, collider, out _, out _, out _))
        {
            RigidBody3D? veh = voxel.TryAcquireDrivableVehicle(hitPos, hitNormal, collider, out _);
            if (veh != null && GodotObject.IsInstanceValid(veh))
            {
                return new RopeEndpoint
                {
                    Body = veh,
                    LocalOffset = veh.ToLocal(hitPos),
                    StaticWorldPos = hitPos,
                    IsStaticVoxel = false
                };
            }
        }

        // 2. If clicking an existing dynamic RigidBody3D (VoxelIslandBody, barrel, anvil, vehicle)
        RigidBody3D? rb = ResolveDynamicBody(collider);
        if (rb != null)
        {
            return new RopeEndpoint
            {
                Body = rb,
                LocalOffset = rb.ToLocal(hitPos),
                StaticWorldPos = hitPos,
                IsStaticVoxel = false
            };
        }

        // 3. Static world voxel or baseplate floor anchor
        bool isAboveFloor = hitPos.Y > 0.16f;
        Vector3 anchorPos = hitPos + hitNormal * 0.06f;
        return new RopeEndpoint
        {
            Body = null,
            StaticWorldPos = anchorPos,
            IsStaticVoxel = isAboveFloor
        };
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

    private int SpawnVoxelRope(RopeEndpoint endA, RopeEndpoint endB)
    {
        while (_activeRopes.Count >= MaxActiveRopes)
        {
            if (GodotObject.IsInstanceValid(_activeRopes[0].Root))
                _activeRopes[0].Root.QueueFree();
            _activeRopes.RemoveAt(0);
        }

        EnsureSharedMeshes();

        Vector3 wa = endA.ResolveWorldPos();
        Vector3 wb = endB.ResolveWorldPos();
        var chain = new RopeMath.VoxelRopeChain(ToNum(wa), ToNum(wb), RopeMath.DefaultSlackFactor);

        var root = new Node3D { Name = $"VoxelRope_{chain.LimbCount}Limbs" };
        AddChild(root);

        const int CubesPerLimb = 3;
        var multiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            InstanceCount = chain.LimbCount * CubesPerLimb,
            Mesh = _sharedLimbMesh
        };

        var limbsInstance = new MultiMeshInstance3D
        {
            Name = "VoxelRopeLimbs",
            Multimesh = multiMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        root.AddChild(limbsInstance);

        var knotA = new MeshInstance3D { Name = "KnotA", Mesh = _sharedKnotMesh, Position = wa };
        var knotB = new MeshInstance3D { Name = "KnotB", Mesh = _sharedKnotMesh, Position = wb };
        root.AddChild(knotA);
        root.AddChild(knotB);

        // Create real unscaled Jolt BoxShape3D colliders per limb so barrels, rubble, anvils & cars
        // physically collide with & catch on the rope! (Strict Jolt zero-scale rule: Scale = Vector3.One)
        var limbColliders = new AnimatableBody3D[chain.LimbCount];
        var sharedLimbShape = new BoxShape3D
        {
            Size = new Vector3(RopeThicknessMeters, RopeThicknessMeters, MathF.Max(0.24f, chain.LimbLength * 0.94f))
        };
        var ropePhysMat = new PhysicsMaterial { Friction = 0.72f, Bounce = 0.08f };

        for (int i = 0; i < chain.LimbCount; i++)
        {
            var colBody = new AnimatableBody3D
            {
                Name = $"RopeLimbCol_{i}",
                SyncToPhysics = false,
                Scale = Vector3.One,
                CollisionLayer = StructuralLayers.StaticStructure,
                CollisionMask = StructuralLayers.CompoundIsland | StructuralLayers.VoronoiShard | StructuralLayers.InteractiveProp,
                PhysicsMaterialOverride = ropePhysMat
            };
            var colShape = new CollisionShape3D
            {
                Scale = Vector3.One,
                Shape = sharedLimbShape
            };
            colBody.AddChild(colShape);
            root.AddChild(colBody);

            // Prevent self-collision between the rope and the two objects it's tied to!
            if (endA.Body != null && GodotObject.IsInstanceValid(endA.Body))
                colBody.AddCollisionExceptionWith(endA.Body);
            if (endB.Body != null && GodotObject.IsInstanceValid(endB.Body))
                colBody.AddCollisionExceptionWith(endB.Body);

            limbColliders[i] = colBody;
        }

        var rope = new ActiveVoxelRope
        {
            EndA = endA,
            EndB = endB,
            Chain = chain,
            Root = root,
            LimbsMesh = limbsInstance,
            KnotA = knotA,
            KnotB = knotB,
            LimbColliders = limbColliders
        };

        SyncRopeVisualsAndColliders(rope);
        _activeRopes.Add(rope);
        return chain.LimbCount;
    }

    private static void CheckStaticAnchorIntegrity(RopeEndpoint ep, IVoxelSandboxEngine? voxel)
    {
        if (ep.Detached || ep.Body != null || !ep.IsStaticVoxel || voxel == null)
            return;

        Vector3 p = ep.StaticWorldPos;
        if (voxel.IsStaticVoxelSolidAt(p) ||
            voxel.IsStaticVoxelSolidAt(p + new Vector3(0.20f, 0f, 0f)) ||
            voxel.IsStaticVoxelSolidAt(p + new Vector3(-0.20f, 0f, 0f)) ||
            voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, -0.20f, 0f)) ||
            voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, 0.20f, 0f)) ||
            voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, 0f, 0.20f)) ||
            voxel.IsStaticVoxelSolidAt(p + new Vector3(0f, 0f, -0.20f)))
        {
            return;
        }

        ep.Detached = true;
    }

    private static void ApplyTwoWayEndpointConstraint(
        RopeEndpoint endA,
        RopeEndpoint endB,
        Vector3 wa,
        Vector3 wb,
        float restLen,
        float dt)
    {
        bool dynA = endA.Body != null && GodotObject.IsInstanceValid(endA.Body);
        bool dynB = endB.Body != null && GodotObject.IsInstanceValid(endB.Body);
        if (!dynA && !dynB)
            return;

        float pull = RopeMath.ComputeEndpointTensionPull(ToNum(wa), ToNum(wb), restLen, out NumVec3 dirNum, out float stretch);
        if (pull <= 0.001f)
            return;

        Vector3 dir = ToGd(dirNum);
        float invMassA = dynA ? 1.0f / MathF.Max(15f, endA.Body!.Mass) : 0f;
        float invMassB = dynB ? 1.0f / MathF.Max(15f, endB.Body!.Mass) : 0f;
        float totalInv = invMassA + invMassB;
        if (totalInv < 1e-6f) return;

        float shareA = invMassA / totalInv;
        float shareB = invMassB / totalInv;

        Vector3 velA = dynA ? endA.Body!.LinearVelocity : Vector3.Zero;
        Vector3 velB = dynB ? endB.Body!.LinearVelocity : Vector3.Zero;
        float sepSpeed = (velB - velA).Dot(dir);
        float correctionSpeed = MathF.Max(0f, sepSpeed) * 0.85f + MathF.Min(pull * dt * 1.45f, 18.0f);

        if (dynA)
        {
            RigidBody3D rbA = endA.Body!;
            rbA.Sleeping = false;
            Vector3 dvA = dir * (correctionSpeed * shareA);
            rbA.LinearVelocity += dvA;
            Vector3 rA = wa - rbA.GlobalPosition;
            rbA.AngularVelocity += rA.Cross(dvA) * 0.12f;
        }

        if (dynB)
        {
            RigidBody3D rbB = endB.Body!;
            rbB.Sleeping = false;
            Vector3 dvB = -dir * (correctionSpeed * shareB);
            rbB.LinearVelocity += dvB;
            Vector3 rB = wb - rbB.GlobalPosition;
            rbB.AngularVelocity += rB.Cross(dvB) * 0.12f;
        }
    }

    private static void SyncRopeVisualsAndColliders(ActiveVoxelRope rope)
    {
        MultiMesh? mm = rope.LimbsMesh.Multimesh;
        if (mm == null) return;

        const int CubesPerLimb = 3;
        NumVec3[] nodes = rope.Chain.Nodes;
        int limbs = rope.Chain.LimbCount;

        for (int i = 0; i < limbs; i++)
        {
            Vector3 p0 = ToGd(nodes[i]);
            Vector3 p1 = ToGd(nodes[i + 1]);
            Vector3 seg = p1 - p0;
            float len = seg.Length();
            if (len < 1e-4f)
            {
                for (int c = 0; c < CubesPerLimb; c++)
                    mm.SetInstanceTransform(i * CubesPerLimb + c, new Transform3D(Basis.Identity.Scaled(Vector3.One * 0.001f), p0));
                continue;
            }

            Vector3 dir = seg / len;
            Vector3 up = MathF.Abs(dir.Y) > 0.94f ? Vector3.Right : Vector3.Up;
            Basis rot = Basis.LookingAt(dir, up);
            Vector3 mid = (p0 + p1) * 0.5f;

            // Emit 3 discrete cubic voxel blocks per limb so the rope is 100% authentic chunky cubes (never stretched!)
            float cubeStepScale = Math.Clamp(len / (CubesPerLimb * 0.22f), 0.85f, 1.25f);
            Basis cubeBasis = rot * Basis.FromScale(new Vector3(1.0f, 1.0f, cubeStepScale));
            for (int c = 0; c < CubesPerLimb; c++)
            {
                float t = (c + 0.5f) / CubesPerLimb;
                Vector3 pos = p0.Lerp(p1, t);
                mm.SetInstanceTransform(i * CubesPerLimb + c, new Transform3D(cubeBasis, pos));
            }

            // Strict Jolt zero-scale rule: set ONLY unscaled rotation + position on the AnimatableBody3D collider!
            if (i < rope.LimbColliders.Length && GodotObject.IsInstanceValid(rope.LimbColliders[i]))
                rope.LimbColliders[i].GlobalTransform = new Transform3D(rot, mid);
        }

        rope.KnotA.GlobalPosition = ToGd(nodes[0]);
        rope.KnotB.GlobalPosition = ToGd(nodes[^1]);
    }

    private bool TryCutNearestRope(Vector3 worldPos, float maxDistMeters)
    {
        int bestIdx = -1;
        float bestDistSq = maxDistMeters * maxDistMeters;

        for (int i = 0; i < _activeRopes.Count; i++)
        {
            NumVec3[] nodes = _activeRopes[i].Chain.Nodes;
            for (int n = 0; n < nodes.Length; n++)
            {
                float dSq = ToGd(nodes[n]).DistanceSquaredTo(worldPos);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx < 0)
            return false;

        ActiveVoxelRope cut = _activeRopes[bestIdx];
        Vector3 mid = ToGd(cut.Chain.Nodes[cut.Chain.Nodes.Length / 2]);
        if (GodotObject.IsInstanceValid(cut.Root))
            cut.Root.QueueFree();
        _activeRopes.RemoveAt(bestIdx);

        SandboxServices.Instance?.ElementalFire?.SpawnFractureDustParticles(
            mid, Vector3.Up, new Color(0.72f, 0.54f, 0.31f, 1.0f), count: 8, spreadRadius: 0.35f, speedScale: 1.0f);
        SandboxServices.Instance?.NotifyStatusToast($"Rope: Snipped voxel rope ({_activeRopes.Count} active)");
        SandboxServices.Instance?.Audio?.PlayUiClick(0.90f);
        return true;
    }

    // =========================================================================
    // Procedural Thick Solid-Color Voxel Rope Limb & Knot Meshes
    // =========================================================================

    private void EnsureSharedMeshes()
    {
        if (_sharedLimbMesh == null)
            _sharedLimbMesh = BuildVoxelRopeLimbMesh();
        if (_sharedKnotMesh == null)
            _sharedKnotMesh = BuildVoxelKnotMesh();
    }

    /// <summary>
    /// Builds a pure discrete cubic voxel block (0.24m × 0.24m × 0.22m) so every rope reads as a crisp
    /// solid-color chain of chunky 3D voxels with zero stretched tubes.
    /// </summary>
    private static ArrayMesh BuildVoxelRopeLimbMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        AddBox(st, Vector3.Zero, new Vector3(RopeThicknessMeters, RopeThicknessMeters, 0.22f));

        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, CreateSolidRopeMaterial());
        return mesh;
    }

    private static ArrayMesh BuildVoxelKnotMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Stepped pure-voxel anchor knot cube
        AddBox(st, Vector3.Zero, new Vector3(0.34f, 0.34f, 0.34f));

        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, CreateSolidRopeMaterial());
        return mesh;
    }

    private static StandardMaterial3D CreateSolidRopeMaterial() => new()
    {
        AlbedoColor = new Color(0.74f, 0.56f, 0.32f, 1.0f), // Warm solid natural hemp rope color
        Roughness = 0.86f,
        Metallic = 0.0f
    };

    private static void AddBox(SurfaceTool st, Vector3 center, Vector3 size)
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

        AddQuad(st, p001, p101, p111, p011);
        AddQuad(st, p100, p000, p010, p110);
        AddQuad(st, p010, p011, p111, p110);
        AddQuad(st, p001, p000, p100, p101);
        AddQuad(st, p101, p100, p110, p111);
        AddQuad(st, p000, p001, p011, p010);
    }

    private static void AddQuad(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        // Godot 4 CW front-face winding so normals point outward
        st.AddVertex(a);
        st.AddVertex(c);
        st.AddVertex(b);
        st.AddVertex(a);
        st.AddVertex(d);
        st.AddVertex(c);
    }

    // =========================================================================
    // Gizmo Aim Previews
    // =========================================================================

    private void DrawSingleAnchorCursor(Vector3 p)
    {
        _gizmo.Clear();
        float r = 0.24f + 0.03f * MathF.Sin(_pulseTime * 7.5f);
        Color col = new(0.95f, 0.78f, 0.36f, 0.92f);
        DrawRing(p + Vector3.Up * 0.04f, r, col);
        _gizmo.Commit();
    }

    private void DrawRopePreview(Vector3 a, Vector3 b)
    {
        _gizmo.Clear();
        float dist = a.DistanceTo(b);
        int limbs = RopeMath.ComputeLimbCount(dist);
        Color ropeCol = new(0.96f, 0.78f, 0.38f, 0.95f);
        Color knotCol = new(1.00f, 0.92f, 0.62f, 0.98f);

        DrawRing(a, 0.28f, knotCol);
        DrawRing(b, 0.28f, knotCol);

        Vector3 prev = a;
        for (int i = 1; i <= limbs; i++)
        {
            float t = i / (float)limbs;
            Vector3 cur = a.Lerp(b, t);
            cur.Y = MathF.Max(0.10f, cur.Y - 4f * t * (1f - t) * MathF.Min(0.45f, dist * 0.06f));
            _gizmo.AddLine(prev, cur, (i & 1) == 0 ? ropeCol : knotCol);
            prev = cur;
        }
        _gizmo.Commit();
    }

    private void DrawRing(Vector3 center, float radius, Color col)
    {
        const int segs = 20;
        for (int i = 0; i < segs; i++)
        {
            float a0 = (i / (float)segs) * MathF.Tau;
            float a1 = ((i + 1) / (float)segs) * MathF.Tau;
            _gizmo.AddLine(
                center + new Vector3(MathF.Cos(a0) * radius, 0f, MathF.Sin(a0) * radius),
                center + new Vector3(MathF.Cos(a1) * radius, 0f, MathF.Sin(a1) * radius),
                col);
        }
    }

    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
}
