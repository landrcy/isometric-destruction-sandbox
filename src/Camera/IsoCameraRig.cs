using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Camera;

/// <summary>
/// Cinema-grade Isometric Camera Rig supporting seamless switching between:
/// - TelephotoIsometric (16° Perspective telephoto lens for realistic depth, reflections, and volumetric raymarching)
/// - TrueOrthographic (zero-perspective architectural projection)
/// Preserves exact world-space framing across lens switches, supports 0.18s cubic ease-out 90° snap yaw,
/// XZ-projected WASD + 1:1 ray-plane Middle-Mouse ground panning, smooth zoom, horizontal Y-layer slicing,
/// dynamic distance-anchored depth fog & 4-cascade shadow fitting, and quadratic harmonic trauma shake.
/// </summary>
public partial class IsoCameraRig : Node3D, ICameraController
{
    public const float TrueIsoPitchDeg = -35.2643897f;
    public const float TelephotoFovDeg = 16.0f;

    public const float MinOrthoSize = 6.0f;
    public const float MaxOrthoSize = 95.0f;
    public const float DefaultOrthoSize = 46.0f;
    public const float OrthoPullbackMeters = 180.0f;
    public const float OrthoCameraNear = 0.1f;
    public const float CameraFar = 950.0f;

    public const int MaxSliceLayer = 24;
    public const int SliceShowAll = 999;
    public const float GridLayerHeightMeters = 2.0f;
    public const float SliceCutOffsetMeters = 0.08f;

    private const float YawSnapDurationSec = 0.18f;
    private const float BaseYawDeg = 45.0f;
    private const float ZoomStepFactor = 0.90f;
    private const float ZoomSmoothSpeed = 14.0f;
    private const float PanSmoothSpeed = 18.0f;
    private const float TraumaDecayPerSec = 1.65f;

    private static readonly float SinIsoPitch = MathF.Sin(Mathf.DegToRad(MathF.Abs(TrueIsoPitchDeg)));
    private static readonly float TwoTanHalfTelephotoFov = 2.0f * MathF.Tan(Mathf.DegToRad(TelephotoFovDeg * 0.5f));

    private Node3D _yawPivot = null!;
    private Node3D _pitchPivot = null!;
    private Camera3D _camera = null!;

    private CameraLensMode _lensMode = CameraLensMode.TelephotoIsometric;
    private bool _hasExplicitLensMode;

    private int _yawStep;
    private float _currentYawDeg = BaseYawDeg;
    private float _yawAnimStartDeg = BaseYawDeg;
    private float _yawAnimTargetDeg = BaseYawDeg;
    private float _yawAnimElapsed = YawSnapDurationSec;
    private bool _isYawAnimating;

    private Vector3 _targetPosition = Vector3.Zero;
    private float _currentFramingSize = DefaultOrthoSize;
    private float _targetFramingSize = DefaultOrthoSize;
    private bool _hasExplicitInitialTarget;
    private bool _isMiddleDragging;

    private int _activeSliceLayer = SliceShowAll;
    private float _trauma;
    private float _shakeTime;
    private float _lastSyncedBudgetDist = -1f;
    private float _lastSyncedBudgetSize = -1f;
    private ulong _lastWallUsec;
    private bool _vehiclePiloting;
    private bool _thirdPersonFollowActive;
    private bool _followPoseInitialized;
    private Vector3 _followCamPos;
    private Vector3 _followLookTarget;
    private Vector3 _followDesiredCamPos;
    private Vector3 _followDesiredLookTarget;

    public Camera3D Camera
    {
        get
        {
            EnsureHierarchy();
            return _camera;
        }
    }

    public int ActiveSliceLayer => _activeSliceLayer;
    public int YawStep => _yawStep;
    public CameraLensMode LensMode => _lensMode;
    public bool IsThirdPersonFollowActive => _thirdPersonFollowActive;

    public event Action<int>? SliceLayerChanged;
    public event Action<int>? YawStepChanged;
    public event Action<CameraLensMode>? LensModeChanged;

    public override void _EnterTree()
    {
        if (string.IsNullOrEmpty(Name))
            Name = "IsoCameraRig";
        ProcessMode = ProcessModeEnum.Always;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        _lastWallUsec = Time.GetTicksUsec();
        EnsureHierarchy();
    }

    public override void _Ready()
    {
        EnsureHierarchy();
        _camera.MakeCurrent();

        if (_hasExplicitInitialTarget)
            GlobalPosition = _targetPosition;
        else
            _targetPosition = GlobalPosition;

        var services = SandboxServices.Instance;
        if (services != null)
        {
            if (!_hasExplicitLensMode && services.Catalog?.Atmosphere != null)
                _lensMode = services.Catalog.Atmosphere.LensMode;

            services.Camera = this;
            services.LightingPresetChanged += OnLightingOrCatalogChanged;
            services.CatalogChanged += OnCatalogChanged;
        }

        _targetFramingSize = Mathf.Clamp(_targetFramingSize, MinOrthoSize, MaxOrthoSize);
        _currentFramingSize = _targetFramingSize;

        ApplyLensAndFramingImmediate();
        ApplySliceShaderUniform();
        SyncDepthFogAndShadows(force: true);
    }

    public override void _ExitTree()
    {
        var services = SandboxServices.Instance;
        if (services != null)
        {
            if (ReferenceEquals(services.Camera, this))
                services.Camera = null;
            services.LightingPresetChanged -= OnLightingOrCatalogChanged;
            services.CatalogChanged -= OnCatalogChanged;
        }
    }

    private void EnsureHierarchy()
    {
        if (_camera != null && IsInstanceValid(_camera))
            return;

        _yawPivot = GetNodeOrNull<Node3D>("YawPivot") ?? new Node3D { Name = "YawPivot" };
        if (_yawPivot.GetParent() == null)
            AddChild(_yawPivot);

        _pitchPivot = _yawPivot.GetNodeOrNull<Node3D>("PitchPivot") ?? new Node3D { Name = "PitchPivot" };
        if (_pitchPivot.GetParent() == null)
            _yawPivot.AddChild(_pitchPivot);

        _camera = _pitchPivot.GetNodeOrNull<Camera3D>("Camera3D") ?? new Camera3D { Name = "Camera3D" };
        if (_camera.GetParent() == null)
            _pitchPivot.AddChild(_camera);

        _yawPivot.RotationDegrees = new Vector3(0f, _currentYawDeg, 0f);
        _pitchPivot.RotationDegrees = new Vector3(TrueIsoPitchDeg, 0f, 0f);
        _camera.Rotation = Vector3.Zero;
        _camera.Far = CameraFar;
        _camera.Fov = TelephotoFovDeg;

        ApplyLensAndFramingImmediate();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventKey keyEvent && keyEvent.Pressed && !keyEvent.Echo)
        {
            if (IsTextInputFocused())
                return;

            if (keyEvent.IsActionPressed("cam_rot_left", allowEcho: false) ||
                (!InputMap.HasAction("cam_rot_left") && keyEvent.PhysicalKeycode == Key.Q))
            {
                RotateYawStep(-1);
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (keyEvent.IsActionPressed("cam_rot_right", allowEcho: false) ||
                (!InputMap.HasAction("cam_rot_right") && keyEvent.PhysicalKeycode == Key.E))
            {
                RotateYawStep(1);
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (keyEvent.IsActionPressed("slice_up", allowEcho: false) ||
                (!InputMap.HasAction("slice_up") && keyEvent.PhysicalKeycode == Key.Pageup))
            {
                StepSliceLayer(1);
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (keyEvent.IsActionPressed("slice_down", allowEcho: false) ||
                (!InputMap.HasAction("slice_down") && keyEvent.PhysicalKeycode == Key.Pagedown))
            {
                StepSliceLayer(-1);
                GetViewport()?.SetInputAsHandled();
                return;
            }
        }
        else if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Middle)
            {
                if (mb.Pressed)
                {
                    if (!IsPointerOverUi())
                    {
                        _isMiddleDragging = true;
                        GetViewport()?.SetInputAsHandled();
                    }
                }
                else if (_isMiddleDragging)
                {
                    _isMiddleDragging = false;
                    GetViewport()?.SetInputAsHandled();
                }
                return;
            }

            if (mb.Pressed && (mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown))
            {
                if (IsPointerOverUi())
                    return;

                int dir = mb.ButtonIndex == MouseButton.WheelUp ? 1 : -1;
                if (mb.ShiftPressed)
                {
                    StepSliceLayer(dir);
                }
                else
                {
                    AdjustZoom(dir);
                }
                GetViewport()?.SetInputAsHandled();
            }
        }
        else if (@event is InputEventMouseMotion mm && _isMiddleDragging)
        {
            ApplyMiddleMouseDrag(mm);
            GetViewport()?.SetInputAsHandled();
        }
    }

    public override void _Input(InputEvent @event)
    {
        // Always release middle-mouse drag even if the cursor ended over a UI control.
        if (_isMiddleDragging && @event is InputEventMouseButton mb &&
            mb.ButtonIndex == MouseButton.Middle && !mb.Pressed)
        {
            _isMiddleDragging = false;
        }
    }

    public override void _Process(double delta)
    {
        EnsureHierarchy();

        // Keep camera 100% real-time responsive during 0.1x/0.25x/0.5x slow-mo, micro-hitstop, AND full Pause!
        ulong nowUsec = Time.GetTicksUsec();
        float wallDt = _lastWallUsec > 0 ? (nowUsec - _lastWallUsec) * 1e-6f : 0f;
        _lastWallUsec = nowUsec;

        float timeScale = (float)Engine.TimeScale;
        float fallbackDt = timeScale > 0.001f ? (float)delta / timeScale : (float)delta;
        float unscaledDt = wallDt > 0.0001f ? wallDt : fallbackDt;
        unscaledDt = Mathf.Clamp(unscaledDt, 0.0f, 0.1f);

        if (_thirdPersonFollowActive)
        {
            UpdateThirdPersonFollow(unscaledDt);
            UpdateTraumaShake(unscaledDt);
            return;
        }

        UpdateYawAnimation(unscaledDt);
        UpdateKeyboardPan(unscaledDt);
        UpdatePositionAndZoom(unscaledDt);
        UpdateTraumaShake(unscaledDt);
        SyncDepthFogAndShadows(force: false);
    }

    public void SetVehiclePiloting(bool piloting)
    {
        _vehiclePiloting = piloting;
        if (!piloting)
            ClearThirdPersonFollow();
    }

    public void SetThirdPersonFollowPose(Vector3 camPos, Vector3 lookTarget, float dt)
    {
        EnsureHierarchy();
        _followDesiredCamPos = camPos;
        _followDesiredLookTarget = lookTarget;

        bool wasActive = _thirdPersonFollowActive;
        _thirdPersonFollowActive = true;

        if (!wasActive || !_followPoseInitialized)
        {
            _followCamPos = camPos;
            _followLookTarget = lookTarget;
            _followPoseInitialized = true;
            ApplyThirdPersonCameraTransform();
            SyncThirdPersonFogAndShadows();
        }
        else if (dt > 0f)
        {
            UpdateThirdPersonFollow(Mathf.Clamp(dt, 0.001f, 0.08f));
        }
    }

    public void ClearThirdPersonFollow()
    {
        if (!_thirdPersonFollowActive && !_followPoseInitialized)
            return;

        _thirdPersonFollowActive = false;
        _followPoseInitialized = false;
        EnsureHierarchy();

        _yawPivot.RotationDegrees = new Vector3(0f, _currentYawDeg, 0f);
        _pitchPivot.RotationDegrees = new Vector3(TrueIsoPitchDeg, 0f, 0f);
        _camera.Rotation = Vector3.Zero;
        ApplyLensAndFramingImmediate();
        SyncDepthFogAndShadows(force: true);
    }

    private void UpdateThirdPersonFollow(float dt)
    {
        if (!_followPoseInitialized) return;

        float posBlend = 1.0f - MathF.Exp(-9.5f * dt);
        float lookBlend = 1.0f - MathF.Exp(-14.0f * dt);
        _followCamPos = _followCamPos.Lerp(_followDesiredCamPos, posBlend);
        _followLookTarget = _followLookTarget.Lerp(_followDesiredLookTarget, lookBlend);

        ApplyThirdPersonCameraTransform();
        SyncThirdPersonFogAndShadows();
    }

    private void ApplyThirdPersonCameraTransform()
    {
        if (_camera == null || !IsInstanceValid(_camera)) return;

        _camera.Projection = Camera3D.ProjectionType.Perspective;
        _camera.Fov = 58.0f;
        _camera.Near = 0.20f;
        _camera.Far = CameraFar;

        Vector3 dir = _followLookTarget - _followCamPos;
        if (dir.LengthSquared() < 1e-4f)
            dir = Vector3.Forward;

        _camera.GlobalTransform = new Transform3D(Basis.LookingAt(dir.Normalized(), Vector3.Up), _followCamPos);
    }

    private void SyncThirdPersonFogAndShadows()
    {
        var services = SandboxServices.Instance;
        if (services == null) return;

        var env = services.StudioEnvironment?.Environment;
        if (env != null && env.FogEnabled && env.FogMode == Godot.Environment.FogModeEnum.Depth)
        {
            env.FogDepthBegin = 72.0f;
            env.FogDepthEnd = 260.0f;
        }

        var sun = services.StudioSun;
        if (sun != null)
        {
            sun.DirectionalShadowMaxDistance = 155.0f;
            sun.DirectionalShadowSplit1 = 0.12f;
            sun.DirectionalShadowSplit2 = 0.32f;
            sun.DirectionalShadowSplit3 = 0.62f;
        }
    }

    public void AddTrauma(float amount)
    {
        // Camera shake disabled per user preference — keep view completely steady
        _trauma = 0f;
    }

    public void TriggerHitstop(float durationSec)
    {
        // Automatic impact hitstop/freeze frames disabled per user preference
    }

    public void SetLensMode(CameraLensMode mode)
    {
        EnsureHierarchy();
        _hasExplicitLensMode = true;
        bool changed = _lensMode != mode;
        _lensMode = mode;

        ApplyLensAndFramingImmediate();
        SyncDepthFogAndShadows(force: true);

        if (changed)
            LensModeChanged?.Invoke(_lensMode);
    }

    public void SetSliceLayer(int layerY)
    {
        int clamped = layerY > MaxSliceLayer ? SliceShowAll : Math.Clamp(layerY, 0, MaxSliceLayer);
        if (_activeSliceLayer == clamped)
        {
            ApplySliceShaderUniform();
            return;
        }

        _activeSliceLayer = clamped;
        ApplySliceShaderUniform();
        SliceLayerChanged?.Invoke(_activeSliceLayer);
    }

    public void ResetView()
    {
        EnsureHierarchy();

        _isMiddleDragging = false;
        _isYawAnimating = false;
        _yawStep = 0;
        _currentYawDeg = BaseYawDeg;
        _yawAnimStartDeg = BaseYawDeg;
        _yawAnimTargetDeg = BaseYawDeg;
        _yawAnimElapsed = YawSnapDurationSec;
        _yawPivot.RotationDegrees = new Vector3(0f, _currentYawDeg, 0f);
        _pitchPivot.RotationDegrees = new Vector3(TrueIsoPitchDeg, 0f, 0f);

        _targetPosition = Vector3.Zero;
        _hasExplicitInitialTarget = true;
        if (IsInsideTree())
            GlobalPosition = Vector3.Zero;
        else
            Position = Vector3.Zero;

        _targetFramingSize = DefaultOrthoSize;
        _currentFramingSize = DefaultOrthoSize;
        ApplyLensAndFramingImmediate();

        _trauma = 0f;
        _camera.HOffset = 0f;
        _camera.VOffset = 0f;

        SetSliceLayer(SliceShowAll);
        SyncDepthFogAndShadows(force: true);
        YawStepChanged?.Invoke(_yawStep);
    }

    public void FocusOn(Vector3 worldPos, float orthoSize)
    {
        EnsureHierarchy();

        _isMiddleDragging = false;
        _targetPosition = ClampToArenaBounds(worldPos);
        _hasExplicitInitialTarget = true;
        if (IsInsideTree())
            GlobalPosition = _targetPosition;
        else
            Position = _targetPosition;

        _targetFramingSize = Mathf.Clamp(orthoSize, MinOrthoSize, MaxOrthoSize);
        _currentFramingSize = _targetFramingSize;
        ApplyLensAndFramingImmediate();
        SyncDepthFogAndShadows(force: true);
    }

    /// <summary>
    /// Smoothly positions the telephoto isometric camera with custom yaw &amp; pitch angles
    /// for automated showcase cinematography without altering standard player Q/E snap behavior.
    /// </summary>
    public void SetCinemaPose(Vector3 worldPos, float orthoSize, float yawDeg, float pitchDeg = TrueIsoPitchDeg)
    {
        EnsureHierarchy();

        _isYawAnimating = false;
        _currentYawDeg = yawDeg;
        _yawAnimStartDeg = yawDeg;
        _yawAnimTargetDeg = yawDeg;
        _yawPivot.RotationDegrees = new Vector3(0f, yawDeg, 0f);
        _pitchPivot.RotationDegrees = new Vector3(Mathf.Clamp(pitchDeg, -62.0f, -18.0f), 0f, 0f);

        FocusOn(worldPos, orthoSize);
    }

    public void RotateYawStep(int deltaSteps)
    {
        if (deltaSteps == 0) return;

        _yawStep = ((_yawStep + deltaSteps) % 4 + 4) % 4;
        _yawAnimStartDeg = _currentYawDeg;
        _yawAnimTargetDeg = (_isYawAnimating ? _yawAnimTargetDeg : _currentYawDeg) + deltaSteps * 90.0f;
        _yawAnimElapsed = 0f;
        _isYawAnimating = true;

        SandboxServices.Instance?.Audio?.PlayUiClick(deltaSteps > 0 ? 1.12f : 0.94f);
        YawStepChanged?.Invoke(_yawStep);
    }

    private float ComputeFocusDistanceForSize(float framingSize)
    {
        if (_lensMode == CameraLensMode.TrueOrthographic)
            return OrthoPullbackMeters;

        // Exact vertical framing match at focus plane: size = 2 * dist * tan(fov/2)
        return framingSize / TwoTanHalfTelephotoFov;
    }

    private void ApplyLensAndFramingImmediate()
    {
        if (_camera == null || !IsInstanceValid(_camera))
            return;

        float clampedSize = Mathf.Clamp(_currentFramingSize, MinOrthoSize, MaxOrthoSize);
        _currentFramingSize = clampedSize;
        _camera.Size = clampedSize;
        _camera.Far = CameraFar;

        if (_lensMode == CameraLensMode.TelephotoIsometric)
        {
            float dist = ComputeFocusDistanceForSize(clampedSize);
            _camera.Projection = Camera3D.ProjectionType.Perspective;
            _camera.Fov = TelephotoFovDeg;
            // Adaptive near plane preserves sharp depth precision for 3D volumetric raymarching & SSFR
            // while keeping ample clearance in front of flying debris.
            _camera.Near = Mathf.Clamp(dist * 0.10f, 0.35f, 12.0f);
            _camera.Position = new Vector3(0f, 0f, dist);
        }
        else
        {
            _camera.Projection = Camera3D.ProjectionType.Orthogonal;
            _camera.Near = OrthoCameraNear;
            _camera.Position = new Vector3(0f, 0f, OrthoPullbackMeters);
        }
    }

    private void SyncDepthFogAndShadows(bool force)
    {
        var services = SandboxServices.Instance;
        if (services == null) return;

        float focusDist = ComputeFocusDistanceForSize(_currentFramingSize);
        float desiredFogBegin = focusDist + MathF.Max(46.0f, _currentFramingSize * 1.10f);
        float desiredFogEnd = desiredFogBegin + MathF.Max(165.0f, _currentFramingSize * 3.80f);
        float desiredShadowMaxDist = MathF.Max(210.0f, focusDist + _currentFramingSize * 1.85f);

        var env = services.StudioEnvironment?.Environment;
        var sun = services.StudioSun;

        bool envNeedsSync = env != null && env.FogEnabled && env.FogMode == Godot.Environment.FogModeEnum.Depth &&
                            (MathF.Abs(env.FogDepthBegin - desiredFogBegin) > 1.0f ||
                             MathF.Abs(env.FogDepthEnd - desiredFogEnd) > 1.0f);
        bool sunNeedsSync = sun != null &&
                            MathF.Abs(sun.DirectionalShadowMaxDistance - desiredShadowMaxDist) > 1.0f;

        if (!force && !envNeedsSync && !sunNeedsSync &&
            MathF.Abs(focusDist - _lastSyncedBudgetDist) < 0.25f &&
            MathF.Abs(_currentFramingSize - _lastSyncedBudgetSize) < 0.15f)
        {
            return;
        }

        if (env != null && sun != null)
        {
            _lastSyncedBudgetDist = focusDist;
            _lastSyncedBudgetSize = _currentFramingSize;
        }

        // Keep depth fog anchored past the solid concrete core & hologram dissolve frontier
        // so buildings and debris stay 100% crisp while the infinite hologram field fades cleanly into the horizon.
        if (env != null && env.FogEnabled && env.FogMode == Godot.Environment.FogModeEnum.Depth)
        {
            env.FogDepthBegin = desiredFogBegin;
            env.FogDepthEnd = desiredFogEnd;
        }

        // Fit 4-cascade directional shadows cleanly around the camera's active focus depth
        // so Telephoto 16° (164m+ pullback) and True Orthographic (180m) keep full sharp shadows at every zoom.
        if (sun != null)
        {
            sun.DirectionalShadowMaxDistance = desiredShadowMaxDist;

            float s1 = Mathf.Clamp((focusDist - _currentFramingSize * 0.32f) / desiredShadowMaxDist, 0.14f, 0.72f);
            float s2 = Mathf.Clamp((focusDist + _currentFramingSize * 0.25f) / desiredShadowMaxDist, s1 + 0.08f, 0.86f);
            float s3 = Mathf.Clamp((focusDist + _currentFramingSize * 0.85f) / desiredShadowMaxDist, s2 + 0.06f, 0.96f);
            sun.DirectionalShadowSplit1 = s1;
            sun.DirectionalShadowSplit2 = s2;
            sun.DirectionalShadowSplit3 = s3;
        }
    }

    private void OnLightingOrCatalogChanged(LightingPresetKind _)
    {
        SyncDepthFogAndShadows(force: true);
    }

    private void OnCatalogChanged()
    {
        SyncDepthFogAndShadows(force: true);
    }

    private void StepSliceLayer(int delta)
    {
        if (delta == 0) return;

        if (delta < 0)
        {
            if (_activeSliceLayer >= SliceShowAll)
            {
                int topOccupied = GetHighestOccupiedLayer(fallbackLayer: 6);
                SetSliceLayer(Math.Clamp(topOccupied, 0, MaxSliceLayer));
            }
            else
            {
                SetSliceLayer(Math.Max(0, _activeSliceLayer - 1));
            }
        }
        else
        {
            if (_activeSliceLayer >= SliceShowAll)
                return;

            if (_activeSliceLayer >= MaxSliceLayer)
                SetSliceLayer(SliceShowAll);
            else
                SetSliceLayer(_activeSliceLayer + 1);
        }

        SandboxServices.Instance?.Audio?.PlayUiClick(delta > 0 ? 1.16f : 0.90f);
    }

    private int GetHighestOccupiedLayer(int fallbackLayer)
    {
        var structural = SandboxServices.Instance?.Structural;
        if (structural == null || structural.StaticPieceCount <= 0)
            return fallbackLayer;

        int maxY = -1;
        foreach (int nodeId in structural.GetAllActiveNodeIds())
        {
            if (structural.TryGetNodeInfo(nodeId, out GridPos pos, out _, out _, out _, out _))
            {
                if (pos.Y > maxY)
                    maxY = pos.Y;
            }
        }

        return maxY >= 0 ? maxY : fallbackLayer;
    }

    private void ApplySliceShaderUniform()
    {
        bool sliced = _activeSliceLayer < SliceShowAll;
        float sliceY = sliced
            ? (_activeSliceLayer + 1) * GridLayerHeightMeters - SliceCutOffsetMeters
            : (float)SliceShowAll;

        DestructionSandbox.Voxel.VoxelMeshBridge.SetCadSliceActive(sliced);
        RenderingServer.GlobalShaderParameterSet("u_slice_y", sliceY);
    }

    private void AdjustZoom(int wheelDir)
    {
        float factor = wheelDir > 0 ? ZoomStepFactor : (1.0f / ZoomStepFactor);
        _targetFramingSize = Mathf.Clamp(_targetFramingSize * factor, MinOrthoSize, MaxOrthoSize);
    }

    private void UpdateYawAnimation(float unscaledDt)
    {
        if (!_isYawAnimating) return;

        _yawAnimElapsed += unscaledDt;
        float t = Mathf.Clamp(_yawAnimElapsed / YawSnapDurationSec, 0f, 1f);
        float inv = 1f - t;
        float eased = 1f - inv * inv * inv; // Cubic ease-out

        _currentYawDeg = Mathf.Lerp(_yawAnimStartDeg, _yawAnimTargetDeg, eased);
        _yawPivot.RotationDegrees = new Vector3(0f, _currentYawDeg, 0f);

        if (t >= 1f)
        {
            _isYawAnimating = false;
            float canonical = BaseYawDeg + _yawStep * 90.0f;
            _currentYawDeg = canonical;
            _yawAnimStartDeg = canonical;
            _yawAnimTargetDeg = canonical;
            _yawPivot.RotationDegrees = new Vector3(0f, canonical, 0f);
        }
    }

    private void GetHorizontalBasis(out Vector3 right, out Vector3 forward)
    {
        Basis basis = IsInsideTree() ? _yawPivot.GlobalBasis : _yawPivot.Basis;
        right = new Vector3(basis.X.X, 0f, basis.X.Z);
        right = right.LengthSquared() > 1e-6f ? right.Normalized() : Vector3.Right;

        forward = new Vector3(-basis.Z.X, 0f, -basis.Z.Z);
        forward = forward.LengthSquared() > 1e-6f ? forward.Normalized() : Vector3.Forward;
    }

    private void UpdateKeyboardPan(float unscaledDt)
    {
        if (_vehiclePiloting || _thirdPersonFollowActive) return;
        if (IsTextInputFocused()) return;
        if (Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Alt) || Input.IsKeyPressed(Key.Meta))
            return;

        float xAxis = 0f;
        float zAxis = 0f;

        if (IsMoveActionPressed("cam_pan_right", Key.D)) xAxis += 1f;
        if (IsMoveActionPressed("cam_pan_left", Key.A)) xAxis -= 1f;
        if (IsMoveActionPressed("cam_pan_forward", Key.W)) zAxis += 1f;
        if (IsMoveActionPressed("cam_pan_back", Key.S)) zAxis -= 1f;

        if (MathF.Abs(xAxis) < 1e-4f && MathF.Abs(zAxis) < 1e-4f)
            return;

        Vector2 inputDir = new Vector2(xAxis, zAxis).Normalized();
        GetHorizontalBasis(out Vector3 right, out Vector3 forward);

        float panSpeed = Mathf.Clamp(_currentFramingSize * 0.90f, 8.0f, 88.0f);
        Vector3 deltaMove = (right * inputDir.X + forward * inputDir.Y) * (panSpeed * unscaledDt);
        _targetPosition = ClampToArenaBounds(_targetPosition + deltaMove);
    }

    private void ApplyMiddleMouseDrag(InputEventMouseMotion mm)
    {
        Viewport? vp = GetViewport();
        if (vp == null) return;

        // True ray-plane differential works identically with 1:1 cursor-to-ground precision
        // in BOTH Telephoto Perspective (16°) and True Orthographic projection.
        var groundPlane = new Plane(Vector3.Up, _targetPosition.Y);
        Vector2 currPos = mm.Position;
        Vector2 prevPos = mm.Position - mm.Relative;

        Vector3? prevHit = groundPlane.IntersectsRay(_camera.ProjectRayOrigin(prevPos), _camera.ProjectRayNormal(prevPos));
        Vector3? currHit = groundPlane.IntersectsRay(_camera.ProjectRayOrigin(currPos), _camera.ProjectRayNormal(currPos));

        Vector3 move;
        float maxStepSq = _currentFramingSize * _currentFramingSize * 4.0f;
        if (prevHit.HasValue && currHit.HasValue)
        {
            move = prevHit.Value - currHit.Value;
            move.Y = 0f;
            if (move.LengthSquared() > maxStepSq)
                move = ComputeFallbackPixelPan(vp, mm.Relative);
        }
        else
        {
            move = ComputeFallbackPixelPan(vp, mm.Relative);
        }

        _targetPosition = ClampToArenaBounds(_targetPosition + move);
        GlobalPosition = _targetPosition;
    }

    private Vector3 ComputeFallbackPixelPan(Viewport vp, Vector2 mouseDelta)
    {
        Vector2 vpSize = vp.GetVisibleRect().Size;
        float refPixels = _camera.KeepAspect == Camera3D.KeepAspectEnum.Width
            ? MathF.Max(1f, vpSize.X)
            : MathF.Max(1f, vpSize.Y);

        float metersPerPixel = _currentFramingSize / refPixels;
        GetHorizontalBasis(out Vector3 right, out Vector3 forward);

        float rightShift = -mouseDelta.X * metersPerPixel;
        float forwardShift = (mouseDelta.Y * metersPerPixel) / MathF.Max(0.1f, SinIsoPitch);
        return right * rightShift + forward * forwardShift;
    }

    private void UpdatePositionAndZoom(float unscaledDt)
    {
        float posAlpha = 1f - MathF.Exp(-PanSmoothSpeed * unscaledDt);
        if (GlobalPosition.DistanceSquaredTo(_targetPosition) > 1e-6f)
            GlobalPosition = GlobalPosition.Lerp(_targetPosition, posAlpha);
        else
            GlobalPosition = _targetPosition;

        float zoomAlpha = 1f - MathF.Exp(-ZoomSmoothSpeed * unscaledDt);
        if (MathF.Abs(_currentFramingSize - _targetFramingSize) > 1e-4f)
        {
            _currentFramingSize = Mathf.Clamp(
                Mathf.Lerp(_currentFramingSize, _targetFramingSize, zoomAlpha),
                MinOrthoSize,
                MaxOrthoSize
            );
            ApplyLensAndFramingImmediate();
        }
        else if (MathF.Abs(_currentFramingSize - _targetFramingSize) > 0f)
        {
            _currentFramingSize = _targetFramingSize;
            ApplyLensAndFramingImmediate();
        }
    }

    private void UpdateTraumaShake(float unscaledDt)
    {
        if (_trauma <= 0f)
        {
            if (_camera.HOffset != 0f || _camera.VOffset != 0f)
            {
                _camera.HOffset = 0f;
                _camera.VOffset = 0f;
            }
            return;
        }

        _shakeTime += unscaledDt;
        float shake = _trauma * _trauma;
        // Scale world-space lateral offset with framing size so screen-space shake amplitude matches
        // across both Telephoto 16° Perspective and True Orthographic at every zoom level.
        float maxOffset = MathF.Max(0.28f, _currentFramingSize * 0.032f);

        // Multi-octave non-commensurate harmonic noise (smooth, deterministic, zero-GC).
        float nx = 0.52f * MathF.Sin(_shakeTime * 37.3f + 0.7f)
                 + 0.31f * MathF.Sin(_shakeTime * 71.9f + 2.1f)
                 + 0.17f * MathF.Cos(_shakeTime * 123.7f + 4.3f);
        float ny = 0.52f * MathF.Cos(_shakeTime * 41.1f + 1.3f)
                 + 0.31f * MathF.Sin(_shakeTime * 79.7f + 3.5f)
                 + 0.17f * MathF.Sin(_shakeTime * 131.3f + 0.4f);

        _camera.HOffset = nx * maxOffset * shake;
        _camera.VOffset = ny * maxOffset * shake;

        _trauma = MathF.Max(0f, _trauma - TraumaDecayPerSec * unscaledDt);
        if (_trauma <= 0.0001f)
        {
            _trauma = 0f;
            _camera.HOffset = 0f;
            _camera.VOffset = 0f;
        }
    }

    private Vector3 ClampToArenaBounds(Vector3 pos)
    {
        float plateSize = SandboxServices.Instance?.Catalog?.Atmosphere.BaseplateSizeMeters ?? 64f;
        float limit = plateSize * 0.85f + 28.0f;
        return new Vector3(
            Mathf.Clamp(pos.X, -limit, limit),
            Mathf.Clamp(pos.Y, -4.0f, MaxSliceLayer * GridLayerHeightMeters + 12.0f),
            Mathf.Clamp(pos.Z, -limit, limit)
        );
    }

    private static bool IsMoveActionPressed(string actionName, Key fallbackKey)
    {
        return InputMap.HasAction(actionName)
            ? Input.IsActionPressed(actionName)
            : Input.IsKeyPressed(fallbackKey);
    }

    private bool IsPointerOverUi()
    {
        return GetViewport()?.GuiGetHoveredControl() != null;
    }

    private bool IsTextInputFocused()
    {
        Control? focused = GetViewport()?.GuiGetFocusOwner();
        return focused is LineEdit or TextEdit or CodeEdit;
    }
}
