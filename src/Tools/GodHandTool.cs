using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 5: Telekinetic God-Hand.
/// - Left-drag loose voxel chunks, debris, or props (RigidBody3D on Layers 3/4/5) to lift,
///   slam into walls/windows, or fling with PD spring velocity control (R/F adjusts lift height).
/// - Hold-drag an intact standing building (Layer 2) to charge a glowing Tension Tether
///   (Cyan -> Amber -> Red), rip a cohesive voxel chunk straight out of the structure,
///   and seamlessly keep holding it to carry, slam, or throw.
/// - Right-click while holding to cancel/drop gently; right-click while empty-handed to
///   deliver a Telekinetic Shockwave Punch (zero fire, blasts craters and shatters connected glass).
/// </summary>
public partial class GodHandTool : Node3D, IDemolitionTool
{
    private enum GrabState
    {
        Idle,
        GrabbingDynamic,
        RippingStatic
    }

    public ToolKind Kind => ToolKind.GodHand;

    private bool _isActive;
    private GrabState _state = GrabState.Idle;

    // Dynamic grab state (Layers 3/4/5)
    private RigidBody3D? _grabbedBody;
    private float _liftPlaneY = 2.5f;
    private Vector3 _dynamicTargetPos;
    private Vector3 _smoothedVelocity;
    private Vector2 _grabStartMousePos;
    private float _grabHeldSec;

    // Static building rip state (Layer 2 — supports both micro-voxel ripping and legacy nodes)
    private int _ripNodeId = -1;
    private bool _ripIsVoxel;
    private string _ripAudioBank = "concrete";
    private Vector3 _ripAnchorPos;
    private Vector3 _ripSurfaceNormal = Vector3.Up;
    private Vector3 _ripHandlePos;
    private float _ripThreshold = 100f;
    private float _ripPullForce;
    private float _ripElapsed;
    private float _slamImpactCooldown;

    // Visuals
    private GizmoCanvas _gizmo = null!;
    private MeshInstance3D _tetherBeamMesh = null!;
    private StandardMaterial3D _tetherBeamMat = null!;
    private OmniLight3D _tetherLight = null!;
    private bool _tensionAudioActive;
    private readonly Random _rng = new();

    private static readonly Color CyanCol  = new(0.14f, 0.85f, 0.96f);
    private static readonly Color AmberCol = new(0.98f, 0.64f, 0.10f);
    private static readonly Color RedCol   = new(0.96f, 0.18f, 0.14f);

    public override void _Ready()
    {
        Name = "GodHandTool";

        _gizmo = new GizmoCanvas("GodHandGizmo");
        AddChild(_gizmo.Instance);

        _tetherBeamMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(CyanCol.R, CyanCol.G, CyanCol.B, 0.88f),
            EmissionEnabled = true,
            Emission = CyanCol,
            EmissionEnergyMultiplier = 3.2f
        };

        _tetherBeamMesh = new MeshInstance3D
        {
            Name = "TensionTetherBeam",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.078f,
                BottomRadius = 0.130f,
                Height = 1.0f,
                RadialSegments = 12
            },
            MaterialOverride = _tetherBeamMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_tetherBeamMesh);

        _tetherLight = new OmniLight3D
        {
            LightColor = CyanCol,
            LightEnergy = 2.4f,
            OmniRange = 6.5f,
            ShadowEnabled = false,
            Visible = false
        };
        AddChild(_tetherLight);
    }

    public override void _ExitTree()
    {
        SilenceTensionAudio();
    }

    public void OnActivated()
    {
        _isActive = true;
        ResetInteraction(flingDynamic: false);
    }

    public void OnDeactivated()
    {
        _isActive = false;
        ResetInteraction(flingDynamic: false);
        _gizmo.Clear();
    }

    public bool IsScriptedOverride => _scriptedOverride;

    public void ClearActiveState()
    {
        if (_scriptedOverride) return;
        ResetInteraction(flingDynamic: false);
        _gizmo.Clear();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        // While carrying a chunk or prop, R / F adjusts telekinetic lift altitude cleanly without conflicting with camera zoom!
        if (_state == GrabState.GrabbingDynamic && @event is InputEventKey key && key.Pressed)
        {
            if (key.Keycode == Key.R)
            {
                _liftPlaneY = Math.Clamp(_liftPlaneY + 1.25f, 1.0f, 22.0f);
                GetViewport().SetInputAsHandled();
                return;
            }
            if (key.Keycode == Key.F)
            {
                _liftPlaneY = Math.Clamp(_liftPlaneY - 1.25f, 0.8f, 22.0f);
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
            {
                if (_state != GrabState.Idle)
                {
                    // Right-click while holding cancels/drops gently
                    ResetInteraction(flingDynamic: false);
                    return;
                }

                if (!pointerOverUi)
                {
                    // Right-Click when empty-handed delivers a Telekinetic Shockwave Punch!
                    DeliverTelekineticShockwavePunch(camera, mb.Position);
                }
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    if (pointerOverUi) return;
                    TryBeginGrabOrRip(camera, mb.Position);
                }
                else if (_state != GrabState.Idle)
                {
                    // Always release cleanly even if pointer moved over HUD (flings dynamic bodies on release!)
                    ResetInteraction(flingDynamic: _state == GrabState.GrabbingDynamic);
                }
            }
        }
    }

    /// <summary>
    /// Delivers an empty-handed Right-Click Telekinetic Shockwave Punch into static walls, windows,
    /// loose voxel debris, and interactive props (zero fire, triggers connected glass ripple cascade).
    /// </summary>
    public bool DeliverTelekineticShockwavePunch(Camera3D camera, Vector2 screenPos)
    {
        var services = SandboxServices.Instance;
        if (services == null || (services.TimeRewind?.IsRewinding ?? false))
            return false;

        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out _))
            return false;

        Vector3 punchDir = (hitPos - camera.GlobalPosition);
        punchDir = punchDir.LengthSquared() > 1e-4f ? punchDir.Normalized() : -hitNormal.Normalized();

        return DeliverTelekineticShockwavePunchAtWorld(hitPos, hitNormal, punchDir);
    }

    public bool DeliverTelekineticShockwavePunchAtWorld(Vector3 hitPos, Vector3 hitNormal, Vector3 punchDir)
    {
        var services = SandboxServices.Instance;
        if (services == null || (services.TimeRewind?.IsRewinding ?? false))
            return false;

        int affected = 0;
        if (services.Structural is IVoxelSandboxEngine voxelEngine)
        {
            affected = voxelEngine.ApplyGodHandShockwavePunch(hitPos, hitNormal, punchDir, radiusMeters: 2.65f, punchForce: 195f);
        }
        else if (services.Structural != null)
        {
            affected = services.Structural.ApplyDamageToDebrisAt(hitPos, 2.6f, 140f, 65f, allowInstantPulverize: false);
        }

        ToolController.Instance?.C4?.ApplyExternalForce(hitPos, 2.85f, 195f);

        PropPhysicsUtil.SpawnBlastFlashVfx(this, hitPos, 2.55f, CyanCol);
        services.Camera?.AddTrauma(Math.Clamp(0.18f + affected * 0.002f, 0.18f, 0.34f));
        services.Audio?.PlayImpact(
            new ImpactAudioEvent("concrete", PropPhysicsUtil.ToSys(hitPos), 145f, true));
        return true;
    }

    private bool _scriptedOverride;

    public void SpawnGlassStrikeFlash(Vector3 worldPos)
    {
        PropPhysicsUtil.SpawnBlastFlashVfx(this, worldPos, 1.35f, new Color(0.58f, 0.94f, 1.0f));
    }

    public void SpawnRipSnapFlash(Vector3 worldPos)
    {
        PropPhysicsUtil.SpawnBlastFlashVfx(this, worldPos, 1.95f, RedCol);
    }

    public void SetScriptedTensionTether(Vector3 anchorPos, Vector3 handlePos, float tensionNorm, float elapsedSec)
    {
        _scriptedOverride = true;
        _state = GrabState.Idle;
        _grabbedBody = null;
        _ripAnchorPos = anchorPos;
        _ripHandlePos = handlePos;
        _ripElapsed = elapsedSec;
        float norm = Mathf.Clamp(tensionNorm, 0f, 1f);
        DrawTensionTether(anchorPos, handlePos, EvaluateTensionColor(norm), norm);
    }

    public void BeginScriptedCarry(RigidBody3D body, Vector3 targetPos)
    {
        if (!GodotObject.IsInstanceValid(body))
            return;
        _scriptedOverride = true;
        _state = GrabState.GrabbingDynamic;
        _grabbedBody = body;
        _grabbedBody.Sleeping = false;
        _dynamicTargetPos = targetPos;
        _liftPlaneY = targetPos.Y;
        _smoothedVelocity = body.LinearVelocity;
        _grabHeldSec = 0f;
        DrawDynamicGrabVisuals();
    }

    public void UpdateScriptedCarryTarget(Vector3 targetPos)
    {
        if (!_scriptedOverride || _state != GrabState.GrabbingDynamic)
            return;
        _dynamicTargetPos = targetPos;
        _liftPlaneY = targetPos.Y;
        DrawDynamicGrabVisuals();
    }

    public void ReleaseScriptedCarry(Vector3 flingVelocity)
    {
        if (_grabbedBody != null && GodotObject.IsInstanceValid(_grabbedBody))
        {
            _grabbedBody.Sleeping = false;
            _grabbedBody.LinearVelocity = flingVelocity;
        }
        ClearScriptedVisuals();
    }

    public void ClearScriptedVisuals()
    {
        _scriptedOverride = false;
        ResetInteraction(flingDynamic: false);
        _gizmo.Clear();
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (_slamImpactCooldown > 0f)
            _slamImpactCooldown = MathF.Max(0f, _slamImpactCooldown - dt);

        if (_scriptedOverride)
        {
            if (_state == GrabState.GrabbingDynamic)
            {
                _grabHeldSec += dt;
                DrawDynamicGrabVisuals();
            }
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();

        switch (_state)
        {
            case GrabState.GrabbingDynamic:
                _grabHeldSec += dt;
                UpdateDynamicDragTarget(camera, mousePos);
                DrawDynamicGrabVisuals();
                break;

            case GrabState.RippingStatic:
                UpdateRipHandleTarget(camera, mousePos);
                TickStaticRipTension(dt, camera, mousePos);
                break;

            default:
                _tetherBeamMesh.Visible = false;
                _tetherLight.Visible = false;
                SilenceTensionAudio();
                if (!pointerOverUi)
                    DrawHoverReticle(camera, mousePos);
                else
                    _gizmo.Clear();
                break;
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || _state != GrabState.GrabbingDynamic)
            return;

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            ResetInteraction(flingDynamic: false);
            return;
        }

        if (_grabbedBody == null || !GodotObject.IsInstanceValid(_grabbedBody) || !_grabbedBody.IsInsideTree() || _grabbedBody.Freeze)
        {
            ResetInteraction(flingDynamic: false);
            return;
        }

        var cfg = SandboxServices.Instance?.Catalog?.Tools?.GodHand ?? new GodHandConfig();
        _grabbedBody.Sleeping = false;

        // Smooth PD spring velocity control so heavy props & ripped voxel chunks feel weighty yet snappy to slam & fling
        Vector3 posErr = _dynamicTargetPos - _grabbedBody.GlobalPosition;
        float gain = Math.Clamp(cfg.SpringStiffness * 0.24f, 5.5f, 26.0f);
        Vector3 desiredVel = posErr * gain;
        float speed = desiredVel.Length();
        if (speed > 42.0f)
            desiredVel = (desiredVel / speed) * 42.0f;

        float dampBlend = 1.0f - MathF.Exp(-MathF.Max(1.0f, cfg.SpringDamping) * dt);
        Vector3 prevVel = _grabbedBody.LinearVelocity;
        _grabbedBody.LinearVelocity = prevVel.Lerp(desiredVel, dampBlend);
        _grabbedBody.AngularVelocity *= MathF.Exp(-4.5f * dt);

        _smoothedVelocity = _smoothedVelocity.Lerp(_grabbedBody.LinearVelocity, MathF.Min(1.0f, dt * 18.0f));

        // Battering-ram slam transfer: if dragging a heavy chunk/prop hard into a static building wall, smash voxels on impact!
        float velDelta = (prevVel - _grabbedBody.LinearVelocity).Length();
        if (_slamImpactCooldown <= 0f &&
            _smoothedVelocity.Length() >= 6.5f &&
            velDelta >= 4.0f &&
            _grabbedBody.Mass >= 15f &&
            SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxelEngine)
        {
            Vector3 probeDir = _smoothedVelocity.Normalized();
            Vector3 probePos = _grabbedBody.GlobalPosition + probeDir * 0.55f;
            if (voxelEngine.TrySampleStaticVoxelAt(probePos, -probeDir, out _, out Vector3 hitCenter, out _))
            {
                if (voxelEngine.ApplyThrownBodyImpact(hitCenter, -probeDir, _grabbedBody.Mass, _smoothedVelocity.Length()))
                {
                    _slamImpactCooldown = 0.16f;
                    SandboxServices.Instance?.Camera?.AddTrauma(0.16f);
                }
            }
        }
    }

    private void TryBeginGrabOrRip(Camera3D camera, Vector2 screenPos)
    {
        uint mask = PhysicsLayers.GrabbableDynamic | PhysicsLayers.StaticStructure | PhysicsLayers.Baseplate;
        if (!ToolRaycastUtil.TryRaycast(camera, screenPos, mask, out RaycastHit hit))
            return;

        // Priority 1: Loose dynamic debris / voxel chunks / barrels / anvils (Layers 3, 4, 5)
        if (hit.Collider is RigidBody3D rb && !rb.Freeze && PropPhysicsUtil.HasPhysicsLayer(rb, PhysicsLayers.GrabbableDynamic))
        {
            BeginHoldingDynamicBody(rb, screenPos);
            SandboxServices.Instance?.Audio?.PlayUiClick(1.18f);
            return;
        }

        // Priority 2: Standing intact structural building (Layer 2) -> Glowing Tension Tether Rip & Carry!
        if (PropPhysicsUtil.HasPhysicsLayer(hit.Collider, PhysicsLayers.StaticStructure))
        {
            var structural = SandboxServices.Instance?.Structural;
            if (structural == null) return;

            if (structural is IVoxelSandboxEngine voxelEngine &&
                voxelEngine.TrySampleStaticVoxelAt(hit.Position, hit.Normal, out string matId, out Vector3 voxelCenter, out float voxelRipThreshold))
            {
                _state = GrabState.RippingStatic;
                _ripIsVoxel = true;
                _ripNodeId = -1;
                _ripAudioBank = matId;
                _ripAnchorPos = voxelCenter;
                _ripSurfaceNormal = hit.Normal.LengthSquared() > 1e-4f ? hit.Normal.Normalized() : Vector3.Up;
                _ripHandlePos = hit.Position;
                _ripThreshold = MathF.Max(8.0f, voxelRipThreshold);
                _ripPullForce = 0f;
                _ripElapsed = 0f;
                SandboxServices.Instance?.Audio?.PlayUiClick(0.92f);
                return;
            }

            // Legacy non-voxel piece fallback
            int nodeId = PropPhysicsUtil.TryResolveStructuralNodeId(hit.Collider, hit.Position, hit.Normal);
            if (nodeId >= 0)
            {
                _state = GrabState.RippingStatic;
                _ripIsVoxel = false;
                _ripNodeId = nodeId;
                _ripAudioBank = "concrete";
                _ripAnchorPos = hit.Position;
                _ripSurfaceNormal = hit.Normal;
                _ripHandlePos = hit.Position;
                _ripThreshold = MathF.Max(8.0f, structural.GetPieceRipThreshold(nodeId));
                _ripPullForce = 0f;
                _ripElapsed = 0f;
                SandboxServices.Instance?.Audio?.PlayUiClick(0.92f);
                return;
            }
        }
    }

    private void BeginHoldingDynamicBody(RigidBody3D rb, Vector2 mousePos)
    {
        _state = GrabState.GrabbingDynamic;
        _grabbedBody = rb;
        _grabStartMousePos = mousePos;
        _grabHeldSec = 0f;
        _liftPlaneY = Math.Clamp(MathF.Max(rb.GlobalPosition.Y + 1.8f, 2.4f), 1.5f, 18.0f);
        _dynamicTargetPos = new Vector3(rb.GlobalPosition.X, _liftPlaneY, rb.GlobalPosition.Z);
        _smoothedVelocity = Vector3.Zero;
        rb.Sleeping = false;
    }

    private void UpdateDynamicDragTarget(Camera3D camera, Vector2 mousePos)
    {
        if (ToolRaycastUtil.TryProjectToHorizontalPlane(camera, mousePos, _liftPlaneY, out Vector3 pt))
        {
            float halfLimit = (SandboxServices.Instance?.TestbedPlate?.SizeMeters ?? 64) * 0.72f;
            _dynamicTargetPos = new Vector3(
                Math.Clamp(pt.X, -halfLimit, halfLimit),
                _liftPlaneY,
                Math.Clamp(pt.Z, -halfLimit, halfLimit)
            );
        }
    }

    private void UpdateRipHandleTarget(Camera3D camera, Vector2 mousePos)
    {
        if (ToolRaycastUtil.TryProjectToHorizontalPlane(camera, mousePos, _ripAnchorPos.Y, out Vector3 pt))
        {
            Vector3 horiz = pt - _ripAnchorPos;
            float dist = horiz.Length();
            // Slight upward lift arc as the player pulls back so ripped roofs/pillars fly free
            float lift = MathF.Min(2.4f, dist * 0.28f);
            _ripHandlePos = pt + Vector3.Up * lift;
        }
    }

    private void TickStaticRipTension(float dt, Camera3D camera, Vector2 mousePos)
    {
        var services = SandboxServices.Instance;
        var structural = services?.Structural;
        if (structural == null)
        {
            ResetInteraction(flingDynamic: false);
            return;
        }

        if (!_ripIsVoxel && !structural.TryGetNodeInfo(_ripNodeId, out _, out _, out _, out _, out _))
        {
            ResetInteraction(flingDynamic: false);
            return;
        }

        if (services?.TimeRewind?.IsRewinding ?? false)
        {
            ResetInteraction(flingDynamic: false);
            return;
        }

        var cfg = services?.Catalog?.Tools?.GodHand ?? new GodHandConfig();
        _ripElapsed += dt;

        Vector3 pullVec = _ripHandlePos - _ripAnchorPos;
        float pullDist = pullVec.Length();

        // Allow charging even on a short steady hold-drag (>= 0.15m) so fragile glass rips snappily!
        bool canCharge = pullDist >= 0.20f || (_ripThreshold <= 16f && _ripElapsed >= 0.05f);
        if (canCharge)
        {
            float effectiveDist = MathF.Max(pullDist, _ripThreshold <= 16f ? 1.2f : 0.35f);
            float distFactor = Math.Clamp(effectiveDist / 3.0f, 0.35f, 1.8f);
            float maxAchievable = MathF.Max(_ripThreshold * 1.15f, cfg.MaxPullForce * Math.Clamp(effectiveDist / 2.0f, 0.35f, 1.0f));
            float chargeDelta = MathF.Max(cfg.MaxPullForce, 145f) * MathF.Max(cfg.RipChargeRate, 0.95f) * distFactor * 0.85f * dt;
            _ripPullForce = MathF.Min(maxAchievable, _ripPullForce + chargeDelta);
        }
        else
        {
            _ripPullForce = MathF.Max(0f, _ripPullForce - cfg.MaxPullForce * 0.85f * dt);
        }

        float tensionNorm = Math.Clamp(_ripPullForce / MathF.Max(1.0f, _ripThreshold), 0.0f, 1.0f);

        // Ramp continuous creak/strain audio with live tension
        _tensionAudioActive = true;
        services?.Audio?.SetGodHandTension(tensionNorm, _ripAnchorPos);

        // Render glowing Tension Tether shifting Cyan -> Amber -> Red with escalating strain vibration
        Color tetherColor = EvaluateTensionColor(tensionNorm);
        DrawTensionTether(_ripAnchorPos, _ripHandlePos, tetherColor, tensionNorm);

        // Once pull force exceeds threshold, rip the voxel chunk clean out AND immediately hold it to carry/slam/throw!
        if (_ripPullForce >= _ripThreshold && canCharge)
        {
            Vector3 pullDir = pullDist > 0.08f ? (pullVec / pullDist) : _ripSurfaceNormal;
            Vector3 pullImpulse = pullDir * (Math.Clamp(MathF.Max(pullDist, 2.0f), 2.0f, 7.5f) * 12.5f * cfg.ThrowVelocityScale)
                + Vector3.Up * 5.2f;

            RigidBody3D? rippedBody = null;
            if (_ripIsVoxel && structural is IVoxelSandboxEngine voxelEngine)
            {
                rippedBody = voxelEngine.RipVoxelClusterAt(_ripAnchorPos, _ripSurfaceNormal, pullImpulse, radiusMeters: 1.05f);
            }
            else if (!_ripIsVoxel)
            {
                structural.RipPiece(_ripNodeId, pullImpulse);
            }

            services?.Camera?.AddTrauma(0.28f);
            services?.Audio?.PlayImpact(new ImpactAudioEvent(_ripAudioBank, PropPhysicsUtil.ToSys(_ripAnchorPos), 135f, true));
            PropPhysicsUtil.SpawnBlastFlashVfx(this, _ripAnchorPos, 1.95f, tetherColor);
            SilenceTensionAudio();

            // Seamlessly transition straight into carrying the ripped chunk while Left-Click is still held!
            if (rippedBody != null && GodotObject.IsInstanceValid(rippedBody))
            {
                _ripIsVoxel = false;
                _ripNodeId = -1;
                _ripPullForce = 0f;
                BeginHoldingDynamicBody(rippedBody, mousePos);
                UpdateDynamicDragTarget(camera, mousePos);
            }
            else
            {
                ResetInteraction(flingDynamic: false);
            }
        }
    }

    private static Color EvaluateTensionColor(float norm)
    {
        if (norm < 0.5f)
            return CyanCol.Lerp(AmberCol, norm * 2.0f);
        return AmberCol.Lerp(RedCol, (norm - 0.5f) * 2.0f);
    }

    private void DrawTensionTether(Vector3 startPos, Vector3 endPos, Color col, float tensionNorm)
    {
        // Escalating vibration jitter as structural bond nears failure
        float jitter = tensionNorm * tensionNorm * 0.085f;
        Vector3 jitterOffset = jitter > 0.002f
            ? new Vector3(
                ((float)_rng.NextDouble() * 2f - 1f) * jitter,
                ((float)_rng.NextDouble() * 2f - 1f) * jitter,
                ((float)_rng.NextDouble() * 2f - 1f) * jitter)
            : Vector3.Zero;

        Vector3 a = startPos + jitterOffset;
        Vector3 b = endPos;
        Vector3 span = b - a;
        float len = span.Length();

        if (len > 0.05f)
        {
            _tetherBeamMesh.Visible = true;
            _tetherBeamMesh.GlobalPosition = (a + b) * 0.5f;
            float thickness = Mathf.Lerp(0.75f, 1.55f, tensionNorm);
            Basis basis = ToolRaycastUtil.BuildBasisFromUpNormal(span / len);
            _tetherBeamMesh.GlobalBasis = basis.Scaled(new Vector3(thickness, len, thickness));

            _tetherBeamMat.AlbedoColor = new Color(col.R, col.G, col.B, 0.88f);
            _tetherBeamMat.Emission = col;
            _tetherBeamMat.EmissionEnergyMultiplier = Mathf.Lerp(2.4f, 6.8f, tensionNorm);
        }
        else
        {
            _tetherBeamMesh.Visible = false;
        }

        _tetherLight.Visible = true;
        _tetherLight.GlobalPosition = a;
        _tetherLight.LightColor = col;
        _tetherLight.LightEnergy = Mathf.Lerp(1.6f, 5.2f, tensionNorm);

        // Anchor ring, handle reticle, and energetic crackling strain arcs in ImmediateMesh
        Color bright = new Color(col.R, col.G, col.B, 0.96f);
        _gizmo.AddRing(startPos, Vector3.Up, Mathf.Lerp(0.45f, 0.95f, tensionNorm), 22, bright, 0.04f);
        _gizmo.AddRing(endPos, Vector3.Up, 0.38f, 18, bright, 0f);
        _gizmo.AddCrosshair(endPos, Vector3.Up, 0.30f, bright, 0f);

        if (len > 0.25f)
        {
            Basis sideBasis = ToolRaycastUtil.BuildBasisFromUpNormal(span / len);
            Vector3 prev = a;
            const int segs = 10;
            for (int i = 1; i <= segs; i++)
            {
                float frac = i / (float)segs;
                float env = MathF.Sin(frac * MathF.PI);
                float wave = MathF.Sin(_ripElapsed * (18f + tensionNorm * 28f) + i * 1.9f);
                float amp = (0.06f + tensionNorm * 0.22f) * env;
                Vector3 pt = a.Lerp(b, frac) + sideBasis.X * (wave * amp) + sideBasis.Z * (MathF.Cos(i * 2.3f + _ripElapsed * 22f) * amp);
                _gizmo.AddLine(prev, pt, bright);
                prev = pt;
            }
        }

        _gizmo.Commit();
    }

    private void DrawDynamicGrabVisuals()
    {
        if (_grabbedBody == null || !GodotObject.IsInstanceValid(_grabbedBody))
        {
            _tetherBeamMesh.Visible = false;
            _tetherLight.Visible = false;
            _gizmo.Clear();
            return;
        }

        Vector3 bodyPos = _grabbedBody.GlobalPosition;
        Vector3 span = _dynamicTargetPos - bodyPos;
        float len = span.Length();

        if (len > 0.08f)
        {
            _tetherBeamMesh.Visible = true;
            _tetherBeamMesh.GlobalPosition = (bodyPos + _dynamicTargetPos) * 0.5f;
            Basis basis = ToolRaycastUtil.BuildBasisFromUpNormal(span / len);
            _tetherBeamMesh.GlobalBasis = basis.Scaled(new Vector3(0.75f, len, 0.75f));
            _tetherBeamMat.AlbedoColor = new Color(CyanCol.R, CyanCol.G, CyanCol.B, 0.72f);
            _tetherBeamMat.Emission = CyanCol;
            _tetherBeamMat.EmissionEnergyMultiplier = 2.8f;
        }
        else
        {
            _tetherBeamMesh.Visible = false;
        }

        _tetherLight.Visible = true;
        _tetherLight.GlobalPosition = bodyPos;
        _tetherLight.LightColor = CyanCol;
        _tetherLight.LightEnergy = 2.2f;

        Color halo = new Color(CyanCol.R, CyanCol.G, CyanCol.B, 0.90f);
        _gizmo.AddRing(bodyPos, Vector3.Up, 0.78f, 24, halo, 0f);
        _gizmo.AddRing(_dynamicTargetPos, Vector3.Up, 0.42f, 18, halo, 0f);

        // Orthographic ground height guide directly beneath grabbed debris
        Vector3 ground = new Vector3(bodyPos.X, 0.03f, bodyPos.Z);
        _gizmo.AddDashedLine(ground, bodyPos, 0.35f, 0.25f, new Color(CyanCol.R, CyanCol.G, CyanCol.B, 0.45f));
        _gizmo.AddFilledDisc(ground, Vector3.Up, 0.55f, 16, new Color(0.05f, 0.14f, 0.18f, 0.35f), 0.03f);
        _gizmo.Commit();
    }

    private void DrawHoverReticle(Camera3D camera, Vector2 mousePos)
    {
        uint mask = PhysicsLayers.GrabbableDynamic | PhysicsLayers.StaticStructure;
        if (ToolRaycastUtil.TryRaycast(camera, mousePos, mask, out RaycastHit hit))
        {
            bool isDynamic = PropPhysicsUtil.HasPhysicsLayer(hit.Collider, PhysicsLayers.GrabbableDynamic);
            Color col;
            float ringRadius;
            if (isDynamic)
            {
                col = new Color(CyanCol.R, CyanCol.G, CyanCol.B, 0.92f);
                ringRadius = 0.62f;
            }
            else if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxelEngine
                     && voxelEngine.TrySampleStaticVoxelAt(hit.Position, hit.Normal, out string matId, out _, out _)
                     && string.Equals(matId, "glass", StringComparison.OrdinalIgnoreCase))
            {
                // Crisp ice-cyan reticle when hovering shatterable connected glass
                col = new Color(0.62f, 0.95f, 1.0f, 0.92f);
                ringRadius = 0.56f;
            }
            else
            {
                col = new Color(AmberCol.R, AmberCol.G, AmberCol.B, 0.85f);
                ringRadius = 0.50f;
            }

            _gizmo.AddRing(hit.Position, hit.Normal, ringRadius, 22, col, 0.05f);
            _gizmo.AddCrosshair(hit.Position, hit.Normal, 0.36f, col, 0.05f);
            _gizmo.Commit();
        }
        else
        {
            _gizmo.Clear();
        }
    }

    private void ResetInteraction(bool flingDynamic)
    {
        if (flingDynamic && _state == GrabState.GrabbingDynamic && _grabbedBody != null && GodotObject.IsInstanceValid(_grabbedBody))
        {
            var cfg = SandboxServices.Instance?.Catalog?.Tools?.GodHand ?? new GodHandConfig();
            Vector3 fling = _smoothedVelocity * cfg.ThrowVelocityScale;
            float flingSpeed = fling.Length();
            if (flingSpeed > 1.5f)
            {
                fling += Vector3.Up * MathF.Min(4.8f, flingSpeed * 0.18f);
                if (fling.Length() > 48.0f)
                    fling = fling.Normalized() * 48.0f;
                _grabbedBody.LinearVelocity = fling;
                SandboxServices.Instance?.Audio?.PlayUiClick(1.28f);
            }
        }

        _state = GrabState.Idle;
        _grabbedBody = null;
        _ripNodeId = -1;
        _ripIsVoxel = false;
        _ripPullForce = 0f;
        _tetherBeamMesh.Visible = false;
        _tetherLight.Visible = false;
        SilenceTensionAudio();
    }

    private void SilenceTensionAudio()
    {
        if (!_tensionAudioActive) return;
        _tensionAudioActive = false;
        SandboxServices.Instance?.Audio?.SetGodHandTension(0f, _ripAnchorPos);
    }
}
