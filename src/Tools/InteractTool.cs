using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Interact &amp; Vehicle Driving / Flight Tool (<see cref="ToolKind.Interact"/>):
///  - Hover any voxel car or truck (Sedan, Pickup, Fuel Tanker Semi) for a crisp emerald selection ring.
///  - Left-Click to hop in and drive immediately with WASD (drives over rubble/curbs AND steers mid-air!).
///  - SPACE = Tap to Jump / Hold to Fly with glowing underbody rocket thrusters · SHIFT = Turbo Boost!
///  - Slamming down from flight onto a building roof triggers a kinetic Sky-Slam roof breach.
///  - Press R anytime while driving/flying to swap into Minecraft-F5-style 3rd-person follow camera trailing behind the vehicle.
///  - Right-Click or Esc = Exit vehicle cleanly.
///  - Automatically displays live vehicle telemetry (speed + altitude) &amp; keybind tooltips on MinimalSandboxHud!
/// </summary>
public partial class InteractTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Interact;

    private GizmoCanvas _gizmo = null!;
    private bool _isActive;
    private float _pulseTime;

    private VoxelIslandBody? _drivingBody;
    private VoxelVehicleKind _drivingKind = VoxelVehicleKind.None;
    private VehicleCameraMode _cameraMode = VehicleCameraMode.SandboxView;
    private float _ramCooldown;
    private float _hudSyncAccum;
    private float _prevForwardSpeedMps;
    private float _prevVerticalSpeedMps;
    private bool _prevFlyHeld;
    private float _altitudeMeters;

    // Underbody rocket thruster VFX attached while driving/flying
    private Node3D? _thrusterRig;
    private CpuParticles3D? _thrusterFlameL;
    private CpuParticles3D? _thrusterFlameR;
    private OmniLight3D? _thrusterGlowLight;

    // Optional scripted inputs for deterministic automated video showcase
    private bool _scriptedDriveActive;
    private float _scriptedThrottle;
    private float _scriptedSteer;
    private bool _scriptedFly;
    private bool _scriptedBoost;

    public bool IsDriving => _drivingBody != null && GodotObject.IsInstanceValid(_drivingBody) && _drivingBody.IsActiveInWorld;
    public VoxelVehicleKind DrivingKind => IsDriving ? _drivingKind : VoxelVehicleKind.None;
    public VehicleCameraMode ActiveCameraMode => _cameraMode;
    public VoxelIslandBody? DrivingBody => IsDriving ? _drivingBody : null;
    public float AltitudeMeters => IsDriving ? _altitudeMeters : 0f;

    public override void _Ready()
    {
        Name = "InteractTool";
        _gizmo = new GizmoCanvas("InteractVehicleGizmo");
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
        if (IsDriving)
            ExitVehicle(showToast: false);
    }

    public void ClearActiveState()
    {
        _gizmo.Clear();
        if (IsDriving)
            ExitVehicle(showToast: false);
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventKey key && key.Pressed && !key.Echo && IsDriving)
        {
            if (!key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
            {
                if (key.Keycode == Key.R)
                {
                    ToggleCameraMode();
                    GetViewport()?.SetInputAsHandled();
                    return;
                }
                if (key.Keycode == Key.Escape)
                {
                    ExitVehicle(showToast: true);
                    GetViewport()?.SetInputAsHandled();
                    return;
                }
            }
        }

        if (pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Right && IsDriving)
            {
                ExitVehicle(showToast: true);
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left && !IsDriving)
            {
                if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? collider))
                {
                    if (TryEnterVehicleAt(hitPos, hitNormal, collider as Node, showToast: true))
                    {
                        GetViewport()?.SetInputAsHandled();
                    }
                    else
                    {
                        SandboxServices.Instance?.NotifyStatusToast("Interact: Click any car or truck (Sedan, Pickup, or Fuel Tanker) to drive & fly!");
                        SandboxServices.Instance?.Audio?.PlayUiClick(0.82f);
                    }
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        _pulseTime += dt;

        if (IsDriving)
        {
            _gizmo.Clear();
            UpdateFollowCamera(dt);
            return;
        }

        if (!_isActive)
        {
            _gizmo.Clear();
            return;
        }

        bool suppressHover = SandboxServices.Instance?.SuppressToolHoverPreviews ?? false;
        if (pointerOverUi || suppressHover || SandboxServices.Instance?.Structural is not IVoxelSandboxEngine voxel)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? collider) &&
            voxel.TryDetectVehicleAt(hitPos, hitNormal, collider as Node, out VoxelVehicleKind kind, out Vector3 vCenter, out float radius))
        {
            DrawVehicleHoverRing(vCenter, radius, kind);
        }
        else
        {
            _gizmo.Clear();
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!IsDriving)
        {
            if (_drivingBody != null)
                ExitVehicle(showToast: false);
            return;
        }

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            ExitVehicle(showToast: false);
            return;
        }

        VoxelIslandBody body = _drivingBody!;
        body.Sleeping = false;

        float simDt = MathF.Min(dt, 1.0f / 24.0f);
        if (_ramCooldown > 0f)
            _ramCooldown = MathF.Max(0f, _ramCooldown - simDt);

        float throttle = 0f;
        float steer = 0f;
        bool flyHeld = false;
        bool boostHeld = false;

        if (_scriptedDriveActive)
        {
            throttle = _scriptedThrottle;
            steer = _scriptedSteer;
            flyHeld = _scriptedFly;
            boostHeld = _scriptedBoost;
        }
        else if (!IsTextInputFocused())
        {
            if (Input.IsKeyPressed(Key.W) || Input.IsKeyPressed(Key.Up)) throttle += 1f;
            if (Input.IsKeyPressed(Key.S) || Input.IsKeyPressed(Key.Down)) throttle -= 1f;
            if (Input.IsKeyPressed(Key.A) || Input.IsKeyPressed(Key.Left)) steer += 1f;
            if (Input.IsKeyPressed(Key.D) || Input.IsKeyPressed(Key.Right)) steer -= 1f;
            flyHeld = Input.IsKeyPressed(Key.Space);
            boostHeld = Input.IsKeyPressed(Key.Shift);
        }

        bool jumpJustPressed = flyHeld && !_prevFlyHeld;
        _prevFlyHeld = flyHeld;

        VehicleDriveMath.VehicleSpec spec = VehicleDriveMath.GetSpec(_drivingKind);
        Vector3 flatFwd = body.GetWorldForwardFlat();
        var voxelEngine = SandboxServices.Instance?.Structural as IVoxelSandboxEngine;

        // Live altitude above baseplate floor (~0.75m chassis center rests at alt 0)
        float restingY = _drivingKind == VoxelVehicleKind.FuelTanker ? 1.15f : 0.72f;
        _altitudeMeters = MathF.Max(0f, body.GlobalPosition.Y - restingY);

        // Ground contact check (near floor or resting on rubble/roof with low vertical motion)
        bool nearSurface = _altitudeMeters <= 0.55f || (MathF.Abs(body.LinearVelocity.Y) < 1.35f && HasSurfaceBelow(body, voxelEngine));
        bool isAirborne = !nearSurface || flyHeld;

        // 1. Sky-Slam Roof Breach check when diving/dropping from flight onto a building roof!
        float downwardSpeed = MathF.Max(-body.LinearVelocity.Y, -_prevVerticalSpeedMps);
        if (downwardSpeed >= 5.5f && _ramCooldown <= 0f && voxelEngine != null)
        {
            if (TryPerformSkySlam(body, downwardSpeed, spec, voxelEngine))
            {
                body.LinearVelocity = new Vector3(body.LinearVelocity.X * 0.72f, MathF.Max(body.LinearVelocity.Y, -2.5f), body.LinearVelocity.Z * 0.72f);
            }
        }

        // 2. Predictive front-bumper kinetic wall-ramming check BEFORE Jolt collision stalls speed!
        float curFwdSpeed = new Vector3(body.LinearVelocity.X, 0f, body.LinearVelocity.Z).Dot(flatFwd);
        float ramSpeed = MathF.Max(curFwdSpeed, _prevForwardSpeedMps) * (boostHeld ? 1.25f : 1.0f);
        if (ramSpeed >= 3.8f && _ramCooldown <= 0f && voxelEngine != null)
        {
            if (TryPerformBumperRam(body, flatFwd, ramSpeed, spec, voxelEngine, out float keptSpeed))
            {
                body.LinearVelocity = new Vector3(flatFwd.X * keptSpeed, body.LinearVelocity.Y, flatFwd.Z * keptSpeed);
            }
        }

        // 3. Detect climbable low rubble / curb / debris pile ahead so vehicles smoothly roll OVER obstacles!
        bool lowObstacleAhead = nearSurface && throttle > 0.10f && HasClimbableObstacleAhead(body, flatFwd, spec, voxelEngine);

        // 4. Full planar drive + mid-air WASD steering & SHIFT turbo boost (works seamlessly on ground AND in sky!)
        VehicleDriveMath.StepPlanarDriveKinematics(
            new NumVec3(body.LinearVelocity.X, body.LinearVelocity.Y, body.LinearVelocity.Z),
            new NumVec3(flatFwd.X, 0f, flatFwd.Z),
            throttle,
            steer,
            handbrake: false,
            boost: boostHeld,
            isAirborne: isAirborne,
            simDt,
            spec,
            out NumVec3 nextVel,
            out float yawRate);

        // 5. Vertical climb / jump / SPACE hold-to-fly rocket lift!
        // Disable gravity while rocket thrusters actively fire so even the 5.8-ton Fuel Tanker lifts off effortlessly!
        body.GravityScale = flyHeld ? 0.0f : 1.0f;

        float nextVy = VehicleDriveMath.StepVerticalFlightAndClimb(
            nextVel.Y,
            _altitudeMeters,
            grounded: nearSurface,
            jumpJustPressed,
            flyHeld,
            boostHeld,
            lowObstacleAhead,
            throttle,
            simDt,
            out bool thrustersFiring);

        body.LinearVelocity = new Vector3(nextVel.X, nextVy, nextVel.Z);

        // Smooth upright stabilization (with subtle nose-up pitch when climbing/flying for dynamic feel!)
        Vector3 upAxis = body.GlobalTransform.Basis.Y;
        Vector3 desiredUp = Vector3.Up;
        if (thrustersFiring || lowObstacleAhead)
        {
            float pitchAmt = lowObstacleAhead ? 0.14f : 0.10f;
            desiredUp = (Vector3.Up - flatFwd * pitchAmt).Normalized();
        }
        Vector3 tiltCorrection = upAxis.Cross(desiredUp) * (isAirborne ? 11.0f : 9.8f);
        body.AngularVelocity = new Vector3(
            Mathf.Lerp(body.AngularVelocity.X, tiltCorrection.X, 0.38f),
            yawRate,
            Mathf.Lerp(body.AngularVelocity.Z, tiltCorrection.Z, 0.38f));

        // Toggle glowing underbody cyan/amber thruster exhaust when flying, jumping, or boosting!
        UpdateThrusterVfx(thrustersFiring || (boostHeld && MathF.Abs(throttle) > 0.1f), boostHeld);

        // Sync any embedded hidden Fuel Tanker explosive cores with the moving/flying semi-truck
        if (body.AttachedFuelCoreProps != null && body.AttachedFuelCoreProps.Count > 0)
        {
            for (int i = 0; i < body.AttachedFuelCoreProps.Count; i++)
            {
                Node3D prop = body.AttachedFuelCoreProps[i];
                if (!GodotObject.IsInstanceValid(prop)) continue;
                float alongOff = i == 0 ? -0.6f : -3.4f;
                prop.GlobalPosition = body.GlobalPosition + flatFwd * alongOff + Vector3.Up * 0.55f;
                if (prop is RigidBody3D rb)
                {
                    rb.LinearVelocity = body.LinearVelocity;
                    rb.AngularVelocity = Vector3.Zero;
                }
            }
        }

        Vector3 postHoriz = new(body.LinearVelocity.X, 0f, body.LinearVelocity.Z);
        _prevForwardSpeedMps = MathF.Max(0f, postHoriz.Dot(flatFwd));
        _prevVerticalSpeedMps = body.LinearVelocity.Y;

        // Keep HUD driving/flight telemetry & speed/altitude readout live (~15 Hz)
        _hudSyncAccum += simDt;
        if (_hudSyncAccum >= 0.065f)
        {
            _hudSyncAccum = 0f;
            float kmh = postHoriz.Length() * 3.6f;
            SandboxServices.Instance?.UpdateVehicleDriveState(true, _drivingKind, _cameraMode, kmh, _altitudeMeters);
        }
    }

    // =========================================================================
    // Public / Scripted Showcase API
    // =========================================================================

    public bool TryEnterVehicleAt(Vector3 hitPos, Vector3 hitNormal, Node? collider, bool showToast = true)
    {
        if (SandboxServices.Instance?.Structural is not IVoxelSandboxEngine voxel)
            return false;

        RigidBody3D? acquired = voxel.TryAcquireDrivableVehicle(hitPos, hitNormal, collider, out VoxelVehicleKind kind);
        if (acquired is not VoxelIslandBody vehicleBody)
            return false;

        EnterVehicle(vehicleBody, kind, showToast);
        return true;
    }

    public bool ScriptedEnterVehicleAt(Vector3 worldPos, bool showToast = false)
    {
        return TryEnterVehicleAt(worldPos, Vector3.Up, null, showToast);
    }

    public void SetScriptedDriveInput(float throttle, float steer, bool flyOrJump = false, bool boost = false)
    {
        _scriptedDriveActive = true;
        _scriptedThrottle = throttle;
        _scriptedSteer = steer;
        _scriptedFly = flyOrJump;
        _scriptedBoost = boost;
    }

    public void ClearScriptedDriveInput()
    {
        _scriptedDriveActive = false;
        _scriptedThrottle = 0f;
        _scriptedSteer = 0f;
        _scriptedFly = false;
        _scriptedBoost = false;
    }

    public void SetCameraMode(VehicleCameraMode mode, bool showToast = true)
    {
        if (!IsDriving) return;
        _cameraMode = mode;

        if (_cameraMode == VehicleCameraMode.ThirdPersonFollow)
        {
            UpdateFollowCamera(0.016f);
            if (showToast)
                SandboxServices.Instance?.NotifyStatusToast("Camera: 3rd-Person Follow (F5 Style) — Press R for Sandbox View");
        }
        else
        {
            SandboxServices.Instance?.Camera?.ClearThirdPersonFollow();
            if (showToast)
                SandboxServices.Instance?.NotifyStatusToast("Camera: Sandbox View — Press R for 3rd-Person Follow");
        }

        SandboxServices.Instance?.Audio?.PlayUiClick(mode == VehicleCameraMode.ThirdPersonFollow ? 1.24f : 0.96f);
        float kmh = _drivingBody != null ? new Vector2(_drivingBody.LinearVelocity.X, _drivingBody.LinearVelocity.Z).Length() * 3.6f : 0f;
        SandboxServices.Instance?.UpdateVehicleDriveState(true, _drivingKind, _cameraMode, kmh, _altitudeMeters);
    }

    public void ToggleCameraMode()
    {
        VehicleCameraMode next = _cameraMode == VehicleCameraMode.SandboxView
            ? VehicleCameraMode.ThirdPersonFollow
            : VehicleCameraMode.SandboxView;
        SetCameraMode(next, showToast: true);
    }

    public void ExitVehicle(bool showToast = true)
    {
        ClearScriptedDriveInput();
        DetachThrusterRig();

        if (_drivingBody != null && GodotObject.IsInstanceValid(_drivingBody))
        {
            _drivingBody.IsPlayerDriving = false;
            _drivingBody.GravityScale = 1.0f;
            _drivingBody.CanSleep = true;
        }

        string prevName = _drivingKind != VoxelVehicleKind.None
            ? VehicleDriveMath.GetSpec(_drivingKind).DisplayName
            : "Vehicle";

        _drivingBody = null;
        _drivingKind = VoxelVehicleKind.None;
        _cameraMode = VehicleCameraMode.SandboxView;
        _prevFlyHeld = false;
        _prevForwardSpeedMps = 0f;
        _prevVerticalSpeedMps = 0f;
        _altitudeMeters = 0f;

        SandboxServices.Instance?.Camera?.SetVehiclePiloting(false);
        SandboxServices.Instance?.UpdateVehicleDriveState(false, VoxelVehicleKind.None, VehicleCameraMode.SandboxView, 0f, 0f);

        if (showToast)
        {
            SandboxServices.Instance?.NotifyStatusToast($"Exited {prevName}");
            SandboxServices.Instance?.Audio?.PlayUiClick(0.88f);
        }
    }

    // =========================================================================
    // Internals
    // =========================================================================

    private void EnterVehicle(VoxelIslandBody body, VoxelVehicleKind kind, bool showToast = true)
    {
        if (IsDriving && !ReferenceEquals(_drivingBody, body))
            ExitVehicle(showToast: false);

        _drivingBody = body;
        _drivingKind = kind;
        _cameraMode = VehicleCameraMode.SandboxView;
        _ramCooldown = 0f;
        _hudSyncAccum = 0f;
        _prevForwardSpeedMps = 0f;
        _prevVerticalSpeedMps = 0f;
        _prevFlyHeld = false;
        _altitudeMeters = 0f;

        body.IsPlayerDriving = true;
        body.GravityScale = 1.0f;
        body.CanSleep = false;
        body.Sleeping = false;

        AttachThrusterRig(body, kind);

        SandboxServices.Instance?.Camera?.SetVehiclePiloting(true);
        SandboxServices.Instance?.UpdateVehicleDriveState(true, _drivingKind, _cameraMode, 0f, 0f);

        if (showToast)
        {
            string name = VehicleDriveMath.GetSpec(kind).DisplayName;
            SandboxServices.Instance?.NotifyStatusToast($"Driving {name} · WASD Drive · SPACE Jump/Fly · SHIFT Boost · R F5 Cam · ESC Exit");
            SandboxServices.Instance?.Audio?.PlayUiClick(1.28f);
        }
    }

    private void AttachThrusterRig(VoxelIslandBody body, VoxelVehicleKind kind)
    {
        DetachThrusterRig();

        _thrusterRig = new Node3D { Name = "VehicleThrusterRig" };
        body.AddChild(_thrusterRig);

        // Align symmetrical hover/rocket thrusters to the vehicle's actual baked local forward axis!
        Vector3 lFwd = body.VehicleLocalForward;
        lFwd.Y = 0f;
        lFwd = lFwd.LengthSquared() > 1e-6f ? lFwd.Normalized() : Vector3.Right;
        Vector3 lRight = new(-lFwd.Z, 0f, lFwd.X);

        float sideHalf = kind == VoxelVehicleKind.FuelTanker ? 0.88f : 0.62f;
        float rearDist = kind == VoxelVehicleKind.FuelTanker ? 3.20f : 1.15f;
        float yUnder = kind == VoxelVehicleKind.FuelTanker ? -0.78f : -0.42f;
        Vector3 exhaustDir = (-lFwd * 0.42f + Vector3.Down).Normalized();

        Vector3 rearLeft = -lFwd * rearDist - lRight * sideHalf + Vector3.Up * yUnder;
        Vector3 rearRight = -lFwd * rearDist + lRight * sideHalf + Vector3.Up * yUnder;

        _thrusterFlameL = CreateThrusterEmitter(rearLeft, exhaustDir, kind == VoxelVehicleKind.FuelTanker ? 0.72f : 0.52f);
        _thrusterFlameR = CreateThrusterEmitter(rearRight, exhaustDir, kind == VoxelVehicleKind.FuelTanker ? 0.72f : 0.52f);
        _thrusterRig.AddChild(_thrusterFlameL);
        _thrusterRig.AddChild(_thrusterFlameR);

        _thrusterGlowLight = new OmniLight3D
        {
            Name = "ThrusterUnderGlow",
            Position = -lFwd * (rearDist * 0.85f) + Vector3.Up * (yUnder - 0.35f),
            LightColor = new Color(0.28f, 0.88f, 1.00f),
            LightEnergy = 3.2f,
            OmniRange = 7.5f,
            OmniAttenuation = 1.3f,
            ShadowEnabled = false,
            Visible = false
        };
        _thrusterRig.AddChild(_thrusterGlowLight);
    }

    private static CpuParticles3D CreateThrusterEmitter(Vector3 localPos, Vector3 exhaustDir, float quadSize)
    {
        var flameMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
            VertexColorUseAsAlbedo = true,
            AlbedoColor = Colors.White
        };

        var mesh = new QuadMesh
        {
            Size = new Vector2(quadSize, quadSize),
            Material = flameMat
        };

        var ramp = new Gradient();
        ramp.SetColor(0, new Color(0.95f, 1.00f, 1.00f, 0.98f));
        ramp.AddPoint(0.32f, new Color(0.20f, 0.88f, 1.00f, 0.90f));
        ramp.AddPoint(0.72f, new Color(1.00f, 0.54f, 0.14f, 0.50f));
        ramp.SetColor(1, new Color(1.00f, 0.28f, 0.05f, 0.0f));

        var scaleCurve = new Curve();
        scaleCurve.AddPoint(new Vector2(0.0f, 0.80f));
        scaleCurve.AddPoint(new Vector2(0.35f, 1.35f));
        scaleCurve.AddPoint(new Vector2(1.0f, 0.20f));

        return new CpuParticles3D
        {
            Position = localPos,
            Emitting = false,
            Amount = 32,
            Lifetime = 0.26,
            Randomness = 0.22f,
            LocalCoords = false,
            Mesh = mesh,
            Direction = exhaustDir,
            Spread = 14.0f,
            Gravity = new Vector3(0f, -2.0f, 0f),
            InitialVelocityMin = 7.5f,
            InitialVelocityMax = 12.0f,
            ScaleAmountMin = 0.80f,
            ScaleAmountMax = 1.35f,
            ScaleAmountCurve = scaleCurve,
            ColorRamp = ramp
        };
    }

    private void UpdateThrusterVfx(bool active, bool boost)
    {
        if (_thrusterFlameL != null && GodotObject.IsInstanceValid(_thrusterFlameL))
            _thrusterFlameL.Emitting = active;
        if (_thrusterFlameR != null && GodotObject.IsInstanceValid(_thrusterFlameR))
            _thrusterFlameR.Emitting = active;
        if (_thrusterGlowLight != null && GodotObject.IsInstanceValid(_thrusterGlowLight))
        {
            _thrusterGlowLight.Visible = active;
            _thrusterGlowLight.LightEnergy = boost ? 4.4f : 2.8f;
            _thrusterGlowLight.LightColor = boost
                ? new Color(1.00f, 0.64f, 0.20f)
                : new Color(0.24f, 0.88f, 1.00f);
        }
    }

    private void DetachThrusterRig()
    {
        if (_thrusterRig != null && GodotObject.IsInstanceValid(_thrusterRig))
            _thrusterRig.QueueFree();
        _thrusterRig = null;
        _thrusterFlameL = null;
        _thrusterFlameR = null;
        _thrusterGlowLight = null;
    }

    private void UpdateFollowCamera(float dt)
    {
        if (_cameraMode != VehicleCameraMode.ThirdPersonFollow || !IsDriving)
            return;

        VoxelIslandBody body = _drivingBody!;
        VehicleDriveMath.VehicleSpec spec = VehicleDriveMath.GetSpec(_drivingKind);
        Vector3 flatFwd = body.GetWorldForwardFlat();

        VehicleDriveMath.ComputeThirdPersonFollowPose(
            new NumVec3(body.GlobalPosition.X, body.GlobalPosition.Y, body.GlobalPosition.Z),
            new NumVec3(flatFwd.X, 0f, flatFwd.Z),
            spec,
            out NumVec3 camPos,
            out NumVec3 lookTarget);

        SandboxServices.Instance?.Camera?.SetThirdPersonFollowPose(
            new Vector3(camPos.X, camPos.Y, camPos.Z),
            new Vector3(lookTarget.X, lookTarget.Y, lookTarget.Z),
            dt);
    }

    private bool HasSurfaceBelow(VoxelIslandBody body, IVoxelSandboxEngine? voxel)
    {
        Vector3 downProbe = body.GlobalPosition + Vector3.Down * 0.85f;
        if (voxel != null && voxel.IsStaticVoxelSolidAt(downProbe))
            return true;

        var space = GetWorld3D()?.DirectSpaceState;
        if (space == null) return false;
        var q = PhysicsRayQueryParameters3D.Create(
            body.GlobalPosition,
            body.GlobalPosition + Vector3.Down * 1.35f,
            PhysicsLayers.SolidWorld,
            new Godot.Collections.Array<Rid> { body.GetRid() });
        var hit = space.IntersectRay(q);
        return hit.Count > 0;
    }

    private bool HasClimbableObstacleAhead(
        VoxelIslandBody body,
        Vector3 flatFwd,
        VehicleDriveMath.VehicleSpec spec,
        IVoxelSandboxEngine? voxel)
    {
        // Probe at ACTUAL WHEEL/TIRE HEIGHT (0.12m..0.55m above chassis bottom!) across left, center, right bumper
        // so curbs, bottom wall sills, and fallen rubble piles ALWAYS trigger smooth step-up climbing!
        float bottomY = body.GlobalPosition.Y - (_drivingKind == VoxelVehicleKind.FuelTanker ? 1.00f : 0.62f);
        float reach = spec.FrontBumperReachMeters + 0.55f;
        Vector3 right = new(-flatFwd.Z, 0f, flatFwd.X);
        float trackW = spec.FrontBumperHalfWidthMeters * 0.68f;

        Vector3 highPt = new(body.GlobalPosition.X + flatFwd.X * reach, bottomY + 1.45f, body.GlobalPosition.Z + flatFwd.Z * reach);
        if (voxel != null && voxel.IsStaticVoxelSolidAt(highPt))
            return false;

        if (voxel != null)
        {
            float[] probeYs = { bottomY + 0.14f, bottomY + 0.46f };
            float[] sideOffs = { 0f, -trackW, trackW };
            for (int yi = 0; yi < probeYs.Length; yi++)
            {
                for (int si = 0; si < sideOffs.Length; si++)
                {
                    Vector3 pt = new Vector3(body.GlobalPosition.X, probeYs[yi], body.GlobalPosition.Z)
                        + flatFwd * reach
                        + right * sideOffs[si];
                    if (voxel.IsStaticVoxelSolidAt(pt))
                        return true;
                }
            }
        }

        // Also detect fallen dynamic rubble islands right ahead of the tires!
        var space = GetWorld3D()?.DirectSpaceState;
        if (space == null) return false;

        var exclude = new Godot.Collections.Array<Rid> { body.GetRid() };
        Vector3 rayFrom = new(body.GlobalPosition.X, bottomY + 0.22f, body.GlobalPosition.Z);
        Vector3 rayTo = rayFrom + flatFwd * (reach + 0.35f);
        var lowHit = space.IntersectRay(PhysicsRayQueryParameters3D.Create(rayFrom, rayTo, PhysicsLayers.SolidWorld, exclude));
        if (lowHit.Count == 0)
            return false;

        // Confirm overhead clearance is clear (not a full building wall)
        Vector3 highFrom = new(body.GlobalPosition.X, bottomY + 1.45f, body.GlobalPosition.Z);
        Vector3 highTo = highFrom + flatFwd * (reach + 0.35f);
        var highHit = space.IntersectRay(PhysicsRayQueryParameters3D.Create(highFrom, highTo, PhysicsLayers.SolidWorld, exclude));
        return highHit.Count == 0;
    }

    private bool TryPerformSkySlam(
        VoxelIslandBody body,
        float downwardSpeedMps,
        VehicleDriveMath.VehicleSpec spec,
        IVoxelSandboxEngine voxel)
    {
        float slamPressure = VehicleDriveMath.ComputeSkySlamPressureKpa(body.Mass, downwardSpeedMps, spec.RamPowerMultiplier);
        if (slamPressure <= 1f)
            return false;

        Vector3 flatFwd = body.GetWorldForwardFlat();
        float underDrop = _drivingKind == VoxelVehicleKind.FuelTanker ? 1.35f : 0.85f;
        Vector3[] underProbes =
        {
            body.GlobalPosition + Vector3.Down * underDrop,
            body.GlobalPosition + Vector3.Down * (underDrop + 0.55f),
            body.GlobalPosition + flatFwd * (spec.FrontBumperReachMeters * 0.55f) + Vector3.Down * (underDrop + 0.25f),
            body.GlobalPosition - flatFwd * (spec.FrontBumperReachMeters * 0.55f) + Vector3.Down * (underDrop + 0.25f)
        };

        Vector3 hitSpot = Vector3.Zero;
        bool hitRoof = false;
        for (int i = 0; i < underProbes.Length; i++)
        {
            if (underProbes[i].Y >= 0.55f && voxel.IsStaticVoxelSolidAt(underProbes[i]))
            {
                hitSpot = underProbes[i];
                hitRoof = true;
                break;
            }
        }
        if (!hitRoof)
            return false;

        // Deliver amplified downward kinetic roof smash!
        int broken = voxel.ApplyVehicleRamImpact(
            hitSpot,
            Vector3.Down,
            body.Mass * 1.55f,
            downwardSpeedMps * 1.45f,
            _drivingKind,
            out _);

        if (broken > 0)
        {
            _ramCooldown = 0.14f;
            SandboxServices.Instance?.Camera?.AddTrauma(Math.Clamp(0.35f + broken / 130f, 0.35f, 0.78f));
            SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
                "concrete",
                new NumVec3(hitSpot.X, hitSpot.Y, hitSpot.Z),
                Math.Clamp(downwardSpeedMps * 3.2f, 18f, 56f),
                true));
            return true;
        }
        return false;
    }

    private bool TryPerformBumperRam(
        VoxelIslandBody body,
        Vector3 flatFwd,
        float fwdSpeed,
        VehicleDriveMath.VehicleSpec spec,
        IVoxelSandboxEngine voxel,
        out float keptSpeed)
    {
        keptSpeed = fwdSpeed;
        Vector3 right = new(-flatFwd.Z, 0f, flatFwd.X);
        float halfW = spec.FrontBumperHalfWidthMeters * 0.78f;

        // Sweep two forward distances ahead of the bumper so walls shatter cleanly BEFORE Jolt stops the car!
        float[] reaches = { spec.FrontBumperReachMeters + 0.35f, spec.FrontBumperReachMeters + 0.85f };
        Vector3 hitSpot = Vector3.Zero;
        bool hitSolid = false;

        for (int rIdx = 0; rIdx < reaches.Length && !hitSolid; rIdx++)
        {
            Vector3 bumperBase = body.GlobalPosition + flatFwd * reaches[rIdx];
            Vector3[] probes =
            {
                bumperBase + Vector3.Up * 0.15f,
                bumperBase + right * halfW + Vector3.Up * 0.15f,
                bumperBase - right * halfW + Vector3.Up * 0.15f,
                bumperBase + Vector3.Up * 0.60f,
                bumperBase + right * halfW + Vector3.Up * 0.60f,
                bumperBase - right * halfW + Vector3.Up * 0.60f
            };
            for (int i = 0; i < probes.Length; i++)
            {
                if (voxel.IsStaticVoxelSolidAt(probes[i]))
                {
                    hitSpot = probes[i];
                    hitSolid = true;
                    break;
                }
            }
        }

        if (!hitSolid) return false;

        int broken = voxel.ApplyVehicleRamImpact(
            hitSpot,
            flatFwd,
            body.Mass,
            fwdSpeed,
            _drivingKind,
            out float speedLossFrac);

        if (broken > 0)
        {
            _ramCooldown = 0.06f;
            float keep = Math.Clamp(1.0f - speedLossFrac, 0.42f, 0.96f);
            keptSpeed = fwdSpeed * keep;

            SandboxServices.Instance?.Camera?.AddTrauma(Math.Clamp(0.18f + broken / 180f, 0.18f, 0.55f));
            SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
                "brick",
                new NumVec3(hitSpot.X, hitSpot.Y, hitSpot.Z),
                Math.Clamp(fwdSpeed * 2.2f, 8f, 42f),
                true));
            return true;
        }

        return false;
    }

    private void DrawVehicleHoverRing(Vector3 center, float radius, VoxelVehicleKind kind)
    {
        _gizmo.Clear();
        float pulse = 1.0f + 0.04f * MathF.Sin(_pulseTime * 7.0f);
        float r = radius * pulse;
        float y = MathF.Max(0.08f, center.Y * 0.15f + 0.08f);
        Color ringCol = new(0.20f, 0.96f, 0.62f, 0.92f);
        Color innerCol = new(0.55f, 1.00f, 0.80f, 0.52f);

        const int segs = 36;
        for (int i = 0; i < segs; i++)
        {
            float a0 = (i / (float)segs) * MathF.Tau;
            float a1 = ((i + 1) / (float)segs) * MathF.Tau;
            Vector3 p0 = new(center.X + MathF.Cos(a0) * r, y, center.Z + MathF.Sin(a0) * r);
            Vector3 p1 = new(center.X + MathF.Cos(a1) * r, y, center.Z + MathF.Sin(a1) * r);
            _gizmo.AddLine(p0, p1, ringCol);

            float ri = r * 0.82f;
            Vector3 q0 = new(center.X + MathF.Cos(a0) * ri, y + 0.02f, center.Z + MathF.Sin(a0) * ri);
            Vector3 q1 = new(center.X + MathF.Cos(a1) * ri, y + 0.02f, center.Z + MathF.Sin(a1) * ri);
            if ((i & 1) == 0)
                _gizmo.AddLine(q0, q1, innerCol);
        }
        _gizmo.Commit();
    }

    private bool IsTextInputFocused()
    {
        Control? focused = GetViewport()?.GuiGetFocusOwner();
        return focused is LineEdit or TextEdit or SpinBox;
    }
}
