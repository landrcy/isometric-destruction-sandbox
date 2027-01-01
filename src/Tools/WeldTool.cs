using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Rigid Voxel Weld Tool (accessible both inside Place Mode and as ToolKind.Weld):
/// - Dynamic &lt;-&gt; Dynamic: real Jolt Generic6DofJoint3D locking all 6 DOFs (with collision exception so touching parts never jitter),
///   auto-promoting clicked static voxel vehicles into live drivable bodies so you can weld Steel Rams, Barrels, Anvils, or Cars together!
/// - Dynamic &lt;-&gt; Static Building/Ground: rigid Jolt Generic6DofJoint3D pinned to a static world anchor that automatically snaps loose
///   with voxel sparks if the supporting static wall voxels are blasted away!
/// - Static &lt;-&gt; Static: stamps an actual 100% breakable StructuralSteel micro-voxel weld beam bridging both points in VoxelWorldCore!
/// Every weld visual (bracket, cooling glowing seam, preview markers, sparks) is 100% pure voxel cubes.
/// </summary>
public partial class WeldTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Weld;

    private const uint WeldRayMask =
        PhysicsLayers.Baseplate |
        PhysicsLayers.StaticStructure |
        PhysicsLayers.CompoundIsland |
        PhysicsLayers.InteractiveProp;

    private const int MaxActiveWelds = 48;

    private struct WeldEndpoint
    {
        public RigidBody3D? Body;
        public Vector3 LocalOrWorldPos;
        public Vector3 StaticCheckPos;
        public bool IsDynamic => Body != null && GodotObject.IsInstanceValid(Body);

        public readonly Vector3 ResolveWorldPos()
        {
            if (Body != null && GodotObject.IsInstanceValid(Body))
                return Body.ToGlobal(LocalOrWorldPos);
            return LocalOrWorldPos;
        }
    }

    private sealed class ActiveWeld
    {
        public required Node3D Root;
        public required Generic6DofJoint3D Joint;
        public StaticBody3D? StaticAnchor;
        public RigidBody3D? BodyA;
        public RigidBody3D? BodyB;
        public Vector3 LocalOffsetOnTrackBody;
        public Vector3 LocalDirOnTrackBody;
        public Vector3 StaticCheckPos;
        public bool RequiresStaticVoxelCheck;
        public required MeshInstance3D BracketMesh;
        public required MeshInstance3D GlowBeadMesh;
        public required StandardMaterial3D GlowBeadMat;
        public float AgeSec;
    }

    private sealed class VoxelSpark
    {
        public required MeshInstance3D Node;
        public Vector3 Velocity;
        public float Life;
        public float MaxLife;
    }

    private readonly List<ActiveWeld> _welds = new(16);
    private readonly List<VoxelSpark> _sparks = new(64);

    private bool _active;
    private bool _hasPendingA;
    private WeldEndpoint _pendingA;

    private bool _scriptedPreviewActive;
    private Vector3 _scriptedPreviewA;
    private Vector3 _scriptedPreviewB;

    private Node3D? _previewRoot;
    private MeshInstance3D? _previewMarkerA;
    private MeshInstance3D? _previewMarkerB;
    private MeshInstance3D? _previewBar;

    private ArrayMesh? _sharedBracketMesh;
    private ArrayMesh? _sharedGlowBeadMesh;
    private ArrayMesh? _sharedSparkMesh;
    private StandardMaterial3D? _sharedSparkMat;

    public int ActiveWeldCount => _welds.Count;

    public override void _EnterTree()
    {
        Name = "WeldTool";
        ProcessMode = ProcessModeEnum.Always;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
    }

    public override void _Ready()
    {
        EnsureSharedMeshes();
        BuildPreviewRig();
    }

    public void OnActivated()
    {
        _active = true;
        _hasPendingA = false;
        HidePreview();
        SandboxServices.Instance?.NotifyStatusToast("Weld: Left-click Object A -> Object B to fuse · Right-click to cut weld");
    }

    public void OnDeactivated()
    {
        _active = false;
        _hasPendingA = false;
        if (!_scriptedPreviewActive)
            HidePreview();
    }

    public void ClearActiveState()
    {
        _hasPendingA = false;
        _scriptedPreviewActive = false;
        HidePreview();
    }

    public void ClearAllWelds()
    {
        for (int i = _welds.Count - 1; i >= 0; i--)
            DisposeWeld(_welds[i]);
        _welds.Clear();

        for (int i = _sparks.Count - 1; i >= 0; i--)
        {
            if (GodotObject.IsInstanceValid(_sparks[i].Node))
                _sparks[i].Node.QueueFree();
        }
        _sparks.Clear();
        ClearActiveState();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_active || pointerOverUi) return;
        var services = SandboxServices.Instance;
        if (services == null || services.TimeRewind is { IsRewinding: true })
            return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (mb.ButtonIndex == MouseButton.Right)
            {
                if (_hasPendingA)
                {
                    _hasPendingA = false;
                    HidePreview();
                    services.Audio?.PlayUiClick(0.85f);
                }
                else
                {
                    TryCutWeldUnderCursor();
                }
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (!TryPickEndpoint(out WeldEndpoint ep))
                    return;

                if (!_hasPendingA)
                {
                    _pendingA = ep;
                    _hasPendingA = true;
                    services.Audio?.PlayUiClick(1.18f);
                    services.NotifyStatusToast("Weld Point A set — click Object B to weld together!");
                }
                else
                {
                    WeldEndpoint a = _pendingA;
                    _hasPendingA = false;
                    HidePreview();
                    CreateWeldBetween(a, ep);
                }
                GetViewport()?.SetInputAsHandled();
            }
        }
    }

    public void Tick(float delta, Camera3D camera, bool pointerOverUi)
    {
        if (pointerOverUi && !_scriptedPreviewActive)
            HidePreview();
    }

    public void TickPhysics(float delta, Camera3D camera, bool pointerOverUi) { }

    public void SetScriptedPreview(Vector3 worldA, Vector3 worldB)
    {
        _scriptedPreviewActive = true;
        _scriptedPreviewA = worldA;
        _scriptedPreviewB = worldB;
        UpdatePreviewVisuals(worldA, worldB, showB: true);
    }

    public void ClearScriptedPreview()
    {
        _scriptedPreviewActive = false;
        if (!_active || !_hasPendingA)
            HidePreview();
    }

    /// <summary>
    /// Deterministic showcase helper: welds two world points (optionally with explicit dynamic bodies)
    /// and returns true when a rigid dynamic weld or static StructuralSteel voxel weld bridge is created.
    /// </summary>
    public bool ScriptedCreateWeld(
        Vector3 worldA,
        Vector3 worldB,
        RigidBody3D? explicitBodyA = null,
        RigidBody3D? explicitBodyB = null)
    {
        WeldEndpoint a = ResolveScriptedEndpoint(worldA, explicitBodyA);
        WeldEndpoint b = ResolveScriptedEndpoint(worldB, explicitBodyB);
        return CreateWeldBetween(a, b);
    }

    private WeldEndpoint ResolveScriptedEndpoint(Vector3 worldPos, RigidBody3D? explicitBody)
    {
        if (explicitBody != null && GodotObject.IsInstanceValid(explicitBody))
        {
            return new WeldEndpoint
            {
                Body = explicitBody,
                LocalOrWorldPos = explicitBody.ToLocal(worldPos),
                StaticCheckPos = worldPos
            };
        }

        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
        {
            if (voxel.TryDetectVehicleAt(worldPos, Vector3.Up, null, out _, out _, out _))
            {
                RigidBody3D? veh = voxel.TryAcquireDrivableVehicle(worldPos, Vector3.Up, null, out _);
                if (veh != null && GodotObject.IsInstanceValid(veh))
                {
                    return new WeldEndpoint
                    {
                        Body = veh,
                        LocalOrWorldPos = veh.ToLocal(worldPos),
                        StaticCheckPos = worldPos
                    };
                }
            }

            RigidBody3D? nearIsland = voxel.FindNearestDynamicIsland(worldPos, 1.15f);
            if (nearIsland != null && GodotObject.IsInstanceValid(nearIsland))
            {
                return new WeldEndpoint
                {
                    Body = nearIsland,
                    LocalOrWorldPos = nearIsland.ToLocal(worldPos),
                    StaticCheckPos = worldPos
                };
            }
        }

        return new WeldEndpoint
        {
            Body = null,
            LocalOrWorldPos = worldPos,
            StaticCheckPos = worldPos
        };
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        UpdateSparks(dt);

        if (_scriptedPreviewActive)
        {
            UpdatePreviewVisuals(_scriptedPreviewA, _scriptedPreviewB, showB: true);
            return;
        }

        if (!_active || SandboxServices.Instance?.SuppressToolHoverPreviews == true)
        {
            HidePreview();
            return;
        }

        if (_hasPendingA)
        {
            Vector3 wa = _pendingA.ResolveWorldPos();
            if (TryRaycastWorld(out Vector3 wb, out _, out _))
                UpdatePreviewVisuals(wa, wb, showB: true);
            else
                UpdatePreviewVisuals(wa, wa, showB: false);
        }
        else if (TryRaycastWorld(out Vector3 hoverPos, out _, out _))
        {
            UpdatePreviewVisuals(hoverPos, hoverPos, showB: false);
        }
        else
        {
            HidePreview();
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        var services = SandboxServices.Instance;
        if (services == null || services.IsPaused || services.TimeRewind is { IsRewinding: true })
            return;

        float dt = (float)delta;
        IVoxelSandboxEngine? voxel = SandboxServices.Instance?.Structural as IVoxelSandboxEngine;

        for (int i = _welds.Count - 1; i >= 0; i--)
        {
            ActiveWeld w = _welds[i];
            w.AgeSec += dt;

            bool broken = !IsWeldStillValid(w, voxel);
            if (broken)
            {
                Vector3 breakPos = GodotObject.IsInstanceValid(w.BracketMesh) ? w.BracketMesh.GlobalPosition : Vector3.Zero;
                SpawnVoxelWeldSparks(breakPos, count: 14);
                DisposeWeld(w);
                _welds.RemoveAt(i);
                continue;
            }

            // Sync voxel weld bracket + cooling glow seam to tracked dynamic body
            RigidBody3D? track = w.BodyA ?? w.BodyB;
            if (track != null && GodotObject.IsInstanceValid(track))
            {
                Vector3 worldPos = track.ToGlobal(w.LocalOffsetOnTrackBody);
                Vector3 worldDir = (track.GlobalTransform.Basis * w.LocalDirOnTrackBody).Normalized();
                if (worldDir.LengthSquared() < 0.1f) worldDir = Vector3.Forward;
                Vector3 up = MathF.Abs(worldDir.Y) > 0.94f ? Vector3.Right : Vector3.Up;
                Basis rot = Basis.LookingAt(worldDir, up);
                var xform = new Transform3D(rot, worldPos);
                w.BracketMesh.GlobalTransform = xform;
                w.GlowBeadMesh.GlobalTransform = xform;
            }

            // Cool molten orange weld bead smoothly into dark gunmetal weld over 1.4s
            float heat = Math.Clamp(1.0f - (w.AgeSec / 1.4f), 0f, 1f);
            w.GlowBeadMat.EmissionEnergyMultiplier = heat * heat * 3.4f;
            w.GlowBeadMat.AlbedoColor = new Color(
                Mathf.Lerp(0.32f, 1.0f, heat),
                Mathf.Lerp(0.34f, 0.56f, heat),
                Mathf.Lerp(0.38f, 0.12f, heat),
                1.0f);
        }
    }

    private static bool IsWeldStillValid(ActiveWeld w, IVoxelSandboxEngine? voxel)
    {
        if (!GodotObject.IsInstanceValid(w.Root) || !GodotObject.IsInstanceValid(w.Joint))
            return false;

        if (w.BodyA != null)
        {
            if (!GodotObject.IsInstanceValid(w.BodyA) || IsBodyRetiredOrDetonated(w.BodyA))
                return false;
        }
        if (w.BodyB != null)
        {
            if (!GodotObject.IsInstanceValid(w.BodyB) || IsBodyRetiredOrDetonated(w.BodyB))
                return false;
        }
        if (w.BodyA == null && w.BodyB == null)
            return false;

        if (w.RequiresStaticVoxelCheck && voxel != null && !voxel.IsStaticVoxelSolidAt(w.StaticCheckPos))
            return false;

        return true;
    }

    private static bool IsBodyRetiredOrDetonated(RigidBody3D rb)
    {
        if (rb is InteractivePropBody prop && (prop.IsDetonated || prop.IsParkedInVoid))
            return true;
        if (rb is VoxelIslandBody island && !island.IsActiveInWorld)
            return true;
        return false;
    }

    private bool CreateWeldBetween(WeldEndpoint a, WeldEndpoint b)
    {
        var services = SandboxServices.Instance;
        IVoxelSandboxEngine? voxel = services?.Structural as IVoxelSandboxEngine;

        Vector3 wa = a.ResolveWorldPos();
        Vector3 wb = b.ResolveWorldPos();
        float span = wa.DistanceTo(wb);
        if (span > PlaceWeldMath.MaxWeldSpanMeters)
        {
            services?.NotifyStatusToast($"Too far to weld ({span:F1}m > {PlaceWeldMath.MaxWeldSpanMeters:F1}m max)");
            services?.Audio?.PlayUiClick(0.55f);
            return false;
        }

        // Case 1: Static <-> Static -> stamp a real 100% breakable StructuralSteel micro-voxel weld beam!
        if (!a.IsDynamic && !b.IsDynamic)
        {
            if (voxel == null) return false;
            int vox = voxel.StampVoxelWeldBridge(wa, wb);
            if (vox > 0)
            {
                Vector3 weldMid = (wa + wb) * 0.5f;
                SpawnVoxelWeldSparks(weldMid, count: 18);
                services?.Audio?.PlayWeldArc(weldMid);
                services?.NotifyStatusToast($"Welded static voxels with steel strut ({vox} micro-voxels)");
                return true;
            }
            return false;
        }

        // Avoid welding a dynamic body to itself
        if (a.IsDynamic && b.IsDynamic && ReferenceEquals(a.Body, b.Body))
        {
            services?.NotifyStatusToast("Click two different objects to weld them together!");
            services?.Audio?.PlayUiClick(0.60f);
            return false;
        }

        // Cap active dynamic welds cleanly
        while (_welds.Count >= MaxActiveWelds)
        {
            DisposeWeld(_welds[0]);
            _welds.RemoveAt(0);
        }

        EnsureSharedMeshes();

        Vector3 seamMid = (wa + wb) * 0.5f;
        Vector3 seamDir = wb - wa;
        if (seamDir.LengthSquared() < 1e-4f) seamDir = Vector3.Right;
        else seamDir = seamDir.Normalized();
        Vector3 up = MathF.Abs(seamDir.Y) > 0.94f ? Vector3.Right : Vector3.Up;
        Basis seamRot = Basis.LookingAt(seamDir, up);

        var root = new Node3D { Name = $"VoxelWeld_{_welds.Count + 1}" };
        AddChild(root);

        RigidBody3D? bodyA = a.IsDynamic ? a.Body : null;
        RigidBody3D? bodyB = b.IsDynamic ? b.Body : null;
        StaticBody3D? staticAnchor = null;
        Vector3 staticCheckPos = Vector3.Zero;
        bool checkStaticVoxel = false;

        PhysicsBody3D nodeA;
        PhysicsBody3D nodeB;

        if (bodyA != null && bodyB != null)
        {
            // Dynamic <-> Dynamic rigid weld!
            nodeA = bodyA;
            nodeB = bodyB;
            bodyA.AddCollisionExceptionWith(bodyB);
            bodyB.AddCollisionExceptionWith(bodyA);
            bodyA.Sleeping = false;
            bodyB.Sleeping = false;
        }
        else
        {
            // Dynamic <-> Static World/Wall rigid weld!
            RigidBody3D dyn = bodyA ?? bodyB!;
            WeldEndpoint staticEp = bodyA == null ? a : b;
            staticAnchor = new StaticBody3D { Name = "WeldStaticAnchor", Position = seamMid };
            root.AddChild(staticAnchor);
            nodeA = staticAnchor;
            nodeB = dyn;
            dyn.Sleeping = false;

            staticCheckPos = staticEp.StaticCheckPos;
            checkStaticVoxel = staticCheckPos.Y > 0.20f && (voxel?.IsStaticVoxelSolidAt(staticCheckPos) ?? false);
        }

        var joint = new Generic6DofJoint3D
        {
            Name = "RigidWeld6DofJoint",
            Position = seamMid,
            ExcludeNodesFromCollision = true
        };
        // Lock all 6 degrees of freedom (X/Y/Z linear + X/Y/Z angular) for a rock-solid rigid weld!
        joint.SetFlagX(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
        joint.SetFlagY(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
        joint.SetFlagZ(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
        joint.SetParamX(Generic6DofJoint3D.Param.LinearLowerLimit, 0f);
        joint.SetParamX(Generic6DofJoint3D.Param.LinearUpperLimit, 0f);
        joint.SetParamY(Generic6DofJoint3D.Param.LinearLowerLimit, 0f);
        joint.SetParamY(Generic6DofJoint3D.Param.LinearUpperLimit, 0f);
        joint.SetParamZ(Generic6DofJoint3D.Param.LinearLowerLimit, 0f);
        joint.SetParamZ(Generic6DofJoint3D.Param.LinearUpperLimit, 0f);

        joint.SetFlagX(Generic6DofJoint3D.Flag.EnableAngularLimit, true);
        joint.SetFlagY(Generic6DofJoint3D.Flag.EnableAngularLimit, true);
        joint.SetFlagZ(Generic6DofJoint3D.Flag.EnableAngularLimit, true);
        joint.SetParamX(Generic6DofJoint3D.Param.AngularLowerLimit, 0f);
        joint.SetParamX(Generic6DofJoint3D.Param.AngularUpperLimit, 0f);
        joint.SetParamY(Generic6DofJoint3D.Param.AngularLowerLimit, 0f);
        joint.SetParamY(Generic6DofJoint3D.Param.AngularUpperLimit, 0f);
        joint.SetParamZ(Generic6DofJoint3D.Param.AngularLowerLimit, 0f);
        joint.SetParamZ(Generic6DofJoint3D.Param.AngularUpperLimit, 0f);

        root.AddChild(joint);
        joint.NodeA = joint.GetPathTo(nodeA);
        joint.NodeB = joint.GetPathTo(nodeB);

        var glowMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(1.0f, 0.56f, 0.12f, 1.0f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.52f, 0.10f, 1.0f),
            EmissionEnergyMultiplier = 3.4f,
            Roughness = 0.35f
        };

        var bracket = new MeshInstance3D
        {
            Name = "VoxelWeldBracket",
            Mesh = _sharedBracketMesh,
            Transform = new Transform3D(seamRot, seamMid),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        var glowBead = new MeshInstance3D
        {
            Name = "VoxelWeldGlowBead",
            Mesh = _sharedGlowBeadMesh,
            MaterialOverride = glowMat,
            Transform = new Transform3D(seamRot, seamMid),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        root.AddChild(bracket);
        root.AddChild(glowBead);

        RigidBody3D trackBody = bodyA ?? bodyB!;
        Vector3 localOff = trackBody.ToLocal(seamMid);
        Vector3 localDir = (trackBody.GlobalTransform.Basis.Inverse() * seamDir).Normalized();

        _welds.Add(new ActiveWeld
        {
            Root = root,
            Joint = joint,
            StaticAnchor = staticAnchor,
            BodyA = bodyA,
            BodyB = bodyB,
            LocalOffsetOnTrackBody = localOff,
            LocalDirOnTrackBody = localDir,
            StaticCheckPos = staticCheckPos,
            RequiresStaticVoxelCheck = checkStaticVoxel,
            BracketMesh = bracket,
            GlowBeadMesh = glowBead,
            GlowBeadMat = glowMat,
            AgeSec = 0f
        });

        SpawnVoxelWeldSparks(seamMid, count: 20);
        services?.Audio?.PlayWeldArc(seamMid);
        services?.NotifyStatusToast(bodyA != null && bodyB != null
            ? $"Welded objects rigidly together! ({_welds.Count} active welds)"
            : $"Welded object rigidly to structure! ({_welds.Count} active welds)");
        return true;
    }

    private void TryCutWeldUnderCursor()
    {
        if (_welds.Count == 0 || !TryRaycastWorld(out Vector3 hitPos, out _, out _))
            return;

        int bestIdx = -1;
        float bestDist = 2.2f;
        for (int i = 0; i < _welds.Count; i++)
        {
            if (!GodotObject.IsInstanceValid(_welds[i].BracketMesh)) continue;
            float d = _welds[i].BracketMesh.GlobalPosition.DistanceTo(hitPos);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0)
        {
            Vector3 p = _welds[bestIdx].BracketMesh.GlobalPosition;
            SpawnVoxelWeldSparks(p, count: 14);
            DisposeWeld(_welds[bestIdx]);
            _welds.RemoveAt(bestIdx);
            SandboxServices.Instance?.Audio?.PlayUiClick(0.82f);
            SandboxServices.Instance?.NotifyStatusToast("Cut weld!");
        }
    }

    private static void DisposeWeld(ActiveWeld w)
    {
        if (w.BodyA != null && w.BodyB != null &&
            GodotObject.IsInstanceValid(w.BodyA) && GodotObject.IsInstanceValid(w.BodyB))
        {
            w.BodyA.RemoveCollisionExceptionWith(w.BodyB);
            w.BodyB.RemoveCollisionExceptionWith(w.BodyA);
        }
        if (GodotObject.IsInstanceValid(w.Root))
            w.Root.QueueFree();
    }

    private bool TryPickEndpoint(out WeldEndpoint ep)
    {
        ep = default;
        if (!TryRaycastWorld(out Vector3 hitPos, out Vector3 hitNormal, out Node? collider))
            return false;

        if (collider is RigidBody3D rb && GodotObject.IsInstanceValid(rb))
        {
            ep = new WeldEndpoint
            {
                Body = rb,
                LocalOrWorldPos = rb.ToLocal(hitPos),
                StaticCheckPos = hitPos
            };
            return true;
        }

        // Auto-promote static voxel vehicles into live dynamic bodies so you can weld onto newly placed cars!
        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel &&
            voxel.TryDetectVehicleAt(hitPos, hitNormal, collider, out _, out _, out _))
        {
            RigidBody3D? veh = voxel.TryAcquireDrivableVehicle(hitPos, hitNormal, collider, out _);
            if (veh != null && GodotObject.IsInstanceValid(veh))
            {
                ep = new WeldEndpoint
                {
                    Body = veh,
                    LocalOrWorldPos = veh.ToLocal(hitPos),
                    StaticCheckPos = hitPos
                };
                return true;
            }
        }

        ep = new WeldEndpoint
        {
            Body = null,
            LocalOrWorldPos = hitPos,
            StaticCheckPos = hitPos - hitNormal * 0.10f
        };
        return true;
    }

    private bool TryRaycastWorld(out Vector3 hitPos, out Vector3 hitNormal, out Node? collider)
    {
        hitPos = Vector3.Zero;
        hitNormal = Vector3.Up;
        collider = null;

        Camera3D? cam = SandboxServices.Instance?.Camera?.Camera ?? GetViewport()?.GetCamera3D();
        Viewport? vp = GetViewport();
        if (cam == null || !GodotObject.IsInstanceValid(cam) || vp == null)
            return false;

        Vector2 mouse = vp.GetMousePosition();
        Vector3 ro = cam.ProjectRayOrigin(mouse);
        Vector3 rd = cam.ProjectRayNormal(mouse);
        var query = PhysicsRayQueryParameters3D.Create(ro, ro + rd * 500f, WeldRayMask);
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(query);
        if (hit.Count > 0)
        {
            hitPos = hit["position"].AsVector3();
            hitNormal = hit["normal"].AsVector3();
            collider = hit["collider"].AsGodotObject() as Node;
            return true;
        }
        return false;
    }

    // =========================================================================
    // 100% Voxel Weld Visuals (Steel Bracket, Glowing Seam, Sparks, Preview)
    // =========================================================================

    private void SpawnVoxelWeldSparks(Vector3 origin, int count)
    {
        EnsureSharedMeshes();
        var rng = new Random((int)(origin.X * 73856 + origin.Z * 19349 + _sparks.Count * 97));
        for (int i = 0; i < count; i++)
        {
            if (_sparks.Count >= 96) break;
            var node = new MeshInstance3D
            {
                Mesh = _sharedSparkMesh,
                MaterialOverride = _sharedSparkMat,
                Position = origin,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            AddChild(node);

            float angle = (float)(rng.NextDouble() * Math.Tau);
            float hSpd = 1.6f + (float)rng.NextDouble() * 3.8f;
            float vSpd = 1.8f + (float)rng.NextDouble() * 4.2f;
            _sparks.Add(new VoxelSpark
            {
                Node = node,
                Velocity = new Vector3(MathF.Cos(angle) * hSpd, vSpd, MathF.Sin(angle) * hSpd),
                Life = 0f,
                MaxLife = 0.28f + (float)rng.NextDouble() * 0.26f
            });
        }
    }

    private void UpdateSparks(float dt)
    {
        for (int i = _sparks.Count - 1; i >= 0; i--)
        {
            VoxelSpark sp = _sparks[i];
            sp.Life += dt;
            if (sp.Life >= sp.MaxLife || !GodotObject.IsInstanceValid(sp.Node))
            {
                if (GodotObject.IsInstanceValid(sp.Node))
                    sp.Node.QueueFree();
                _sparks.RemoveAt(i);
                continue;
            }
            sp.Velocity.Y -= 14.0f * dt;
            sp.Node.Position += sp.Velocity * dt;
            float s = Math.Clamp(1.0f - sp.Life / sp.MaxLife, 0.1f, 1.0f);
            sp.Node.Scale = Vector3.One * s;
        }
    }

    private void BuildPreviewRig()
    {
        _previewRoot = new Node3D { Name = "WeldPreviewRig", Visible = false };
        AddChild(_previewRoot);

        var mat = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(1.0f, 0.68f, 0.16f, 0.85f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.58f, 0.10f, 1.0f),
            EmissionEnergyMultiplier = 1.8f,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };

        var markerBox = new BoxMesh { Size = new Vector3(0.32f, 0.32f, 0.32f) };
        var barBox = new BoxMesh { Size = new Vector3(0.14f, 0.14f, 1.0f) };

        _previewMarkerA = new MeshInstance3D { Mesh = markerBox, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _previewMarkerB = new MeshInstance3D { Mesh = markerBox, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _previewBar = new MeshInstance3D { Mesh = barBox, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };

        _previewRoot.AddChild(_previewMarkerA);
        _previewRoot.AddChild(_previewMarkerB);
        _previewRoot.AddChild(_previewBar);
    }

    private void UpdatePreviewVisuals(Vector3 a, Vector3 b, bool showB)
    {
        if (_previewRoot == null || _previewMarkerA == null || _previewMarkerB == null || _previewBar == null)
            return;

        _previewRoot.Visible = true;
        _previewMarkerA.GlobalPosition = a;
        _previewMarkerB.Visible = showB;
        _previewBar.Visible = showB;

        if (showB)
        {
            _previewMarkerB.GlobalPosition = b;
            Vector3 d = b - a;
            float len = d.Length();
            if (len > 0.05f)
            {
                Vector3 dir = d / len;
                Vector3 up = MathF.Abs(dir.Y) > 0.94f ? Vector3.Right : Vector3.Up;
                Basis rot = Basis.LookingAt(dir, up) * Basis.FromScale(new Vector3(1f, 1f, len));
                _previewBar.GlobalTransform = new Transform3D(rot, (a + b) * 0.5f);
            }
            else
            {
                _previewBar.Visible = false;
            }
        }
    }

    private void HidePreview()
    {
        if (_previewRoot != null)
            _previewRoot.Visible = false;
    }

    private void EnsureSharedMeshes()
    {
        if (_sharedBracketMesh == null)
            _sharedBracketMesh = BuildVoxelWeldBracketMesh();
        if (_sharedGlowBeadMesh == null)
            _sharedGlowBeadMesh = BuildVoxelGlowBeadMesh();
        if (_sharedSparkMesh == null)
        {
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            AddBox(st, Vector3.Zero, new Vector3(0.08f, 0.08f, 0.08f));
            st.GenerateNormals();
            _sharedSparkMesh = st.Commit();
        }
        if (_sharedSparkMat == null)
        {
            _sharedSparkMat = new StandardMaterial3D
            {
                AlbedoColor = new Color(1.0f, 0.80f, 0.25f, 1.0f),
                EmissionEnabled = true,
                Emission = new Color(1.0f, 0.65f, 0.14f, 1.0f),
                EmissionEnergyMultiplier = 3.2f,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
            };
        }
    }

    private static ArrayMesh BuildVoxelWeldBracketMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // 100% voxel forged steel clamp + twin side bolts
        AddBox(st, Vector3.Zero, new Vector3(0.32f, 0.24f, 0.42f));
        AddBox(st, new Vector3(0f, 0f, -0.22f), new Vector3(0.40f, 0.32f, 0.12f));
        AddBox(st, new Vector3(0f, 0f,  0.22f), new Vector3(0.40f, 0.32f, 0.12f));

        st.GenerateNormals();
        ArrayMesh mesh = st.Commit();
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D
        {
            AlbedoColor = new Color(0.28f, 0.31f, 0.36f, 1.0f),
            Roughness = 0.52f,
            Metallic = 0.65f
        });
        return mesh;
    }

    private static ArrayMesh BuildVoxelGlowBeadMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        AddBox(st, Vector3.Zero, new Vector3(0.36f, 0.12f, 0.16f));
        AddBox(st, Vector3.Zero, new Vector3(0.16f, 0.30f, 0.16f));
        st.GenerateNormals();
        return st.Commit();
    }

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
        st.AddVertex(a); st.AddVertex(c); st.AddVertex(b);
        st.AddVertex(a); st.AddVertex(d); st.AddVertex(c);
    }
}
