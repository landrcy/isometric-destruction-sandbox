using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Camera;

/// <summary>
/// True isometric orthographic camera rig (CameraRig -> YawPivot -> PitchPivot[-35.264°] -> Camera3D)
/// with 0.18s cubic ease-out 90° snap yaw, XZ-projected WASD + Middle-Mouse ground panning,
/// scroll zoom, horizontal Y-layer slicing (u_slice_y), and harmonic trauma shake.
/// </summary>
public partial class IsoCameraRig : Node3D, ICameraController
{
    public const float TrueIsoPitchDeg = -35.2643897f;
    public const float MinOrthoSize = 12.0f;
    public const float MaxOrthoSize = 95.0f;
    public const float DefaultOrthoSize = 46.0f;
    public const float CameraPullbackMeters = 180.0f;
    public const float CameraNear = 0.1f;
    public const float CameraFar = 600.0f;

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

    private Node3D _yawPivot = null!;
    private Node3D _pitchPivot = null!;
    private Camera3D _camera = null!;

    private int _yawStep;
    private float _currentYawDeg = BaseYawDeg;
    private float _yawAnimStartDeg = BaseYawDeg;
    private float _yawAnimTargetDeg = BaseYawDeg;
    private float _yawAnimElapsed = YawSnapDurationSec;
    private bool _isYawAnimating;

    private Vector3 _targetPosition = Vector3.Zero;
    private float _targetOrthoSize = DefaultOrthoSize;
    private bool _hasExplicitInitialTarget;
    private bool _isMiddleDragging;

    private int _activeSliceLayer = SliceShowAll;
    private float _trauma;
    private float _shakeTime;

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

    public event Action<int>? SliceLayerChanged;
    public event Action<int>? YawStepChanged;

    public override void _EnterTree()
    {
        if (string.IsNullOrEmpty(Name))
            Name = "IsoCameraRig";
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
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

        _targetOrthoSize = Mathf.Clamp(_targetOrthoSize, MinOrthoSize, MaxOrthoSize);
        _camera.Size = _targetOrthoSize;

        ApplySliceShaderUniform();

        if (SandboxServices.Instance != null)
            SandboxServices.Instance.Camera = this;
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null && ReferenceEquals(SandboxServices.Instance.Camera, this))
            SandboxServices.Instance.Camera = null;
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

        _camera.Projection = Camera3D.ProjectionType.Orthogonal;
        _camera.Size = Mathf.Clamp(_targetOrthoSize, MinOrthoSize, MaxOrthoSize);
        _camera.Near = CameraNear;
        _camera.Far = CameraFar;
        _camera.Position = new Vector3(0f, 0f, CameraPullbackMeters);
        _camera.Rotation = Vector3.Zero;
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
            ApplyMiddleMouseDrag(mm.Relative);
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

        // Keep camera responsive during 0.25x slow-mo and micro-hitstop.
        float timeScale = (float)Engine.TimeScale;
        float unscaledDt = timeScale > 0.001f ? (float)delta / timeScale : (float)delta;
        unscaledDt = Mathf.Clamp(unscaledDt, 0.0f, 0.1f);

        UpdateYawAnimation(unscaledDt);
        UpdateKeyboardPan(unscaledDt);
        UpdatePositionAndZoom(unscaledDt);
        UpdateTraumaShake(unscaledDt);
    }

    public void AddTrauma(float amount)
    {
        if (amount <= 0f) return;
        _trauma = Mathf.Clamp(_trauma + amount, 0f, 1f);
    }

    public void TriggerHitstop(float durationSec)
    {
        SandboxServices.Instance?.TriggerMicroHitstop(durationSec);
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

        _targetPosition = Vector3.Zero;
        _hasExplicitInitialTarget = true;
        if (IsInsideTree())
            GlobalPosition = Vector3.Zero;
        else
            Position = Vector3.Zero;

        _targetOrthoSize = DefaultOrthoSize;
        _camera.Size = DefaultOrthoSize;

        _trauma = 0f;
        _camera.HOffset = 0f;
        _camera.VOffset = 0f;

        SetSliceLayer(SliceShowAll);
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

        _targetOrthoSize = Mathf.Clamp(orthoSize, MinOrthoSize, MaxOrthoSize);
        _camera.Size = _targetOrthoSize;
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
        float sliceY = _activeSliceLayer >= SliceShowAll
            ? (float)SliceShowAll
            : (_activeSliceLayer + 1) * GridLayerHeightMeters - SliceCutOffsetMeters;

        RenderingServer.GlobalShaderParameterSet("u_slice_y", sliceY);
    }

    private void AdjustZoom(int wheelDir)
    {
        float factor = wheelDir > 0 ? ZoomStepFactor : (1.0f / ZoomStepFactor);
        _targetOrthoSize = Mathf.Clamp(_targetOrthoSize * factor, MinOrthoSize, MaxOrthoSize);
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
        Basis basis = _yawPivot.GlobalBasis;
        right = new Vector3(basis.X.X, 0f, basis.X.Z);
        right = right.LengthSquared() > 1e-6f ? right.Normalized() : Vector3.Right;

        forward = new Vector3(-basis.Z.X, 0f, -basis.Z.Z);
        forward = forward.LengthSquared() > 1e-6f ? forward.Normalized() : Vector3.Forward;
    }

    private void UpdateKeyboardPan(float unscaledDt)
    {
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

        float panSpeed = Mathf.Clamp(_camera.Size * 0.90f, 10.0f, 88.0f);
        Vector3 deltaMove = (right * inputDir.X + forward * inputDir.Y) * (panSpeed * unscaledDt);
        _targetPosition = ClampToArenaBounds(_targetPosition + deltaMove);
    }

    private void ApplyMiddleMouseDrag(Vector2 mouseDelta)
    {
        Viewport? vp = GetViewport();
        if (vp == null) return;

        Vector2 vpSize = vp.GetVisibleRect().Size;
        float refPixels = _camera.KeepAspect == Camera3D.KeepAspectEnum.Width
            ? MathF.Max(1f, vpSize.X)
            : MathF.Max(1f, vpSize.Y);

        float metersPerPixel = _camera.Size / refPixels;
        GetHorizontalBasis(out Vector3 right, out Vector3 forward);

        float rightShift = -mouseDelta.X * metersPerPixel;
        float forwardShift = (mouseDelta.Y * metersPerPixel) / MathF.Max(0.1f, SinIsoPitch);

        Vector3 move = right * rightShift + forward * forwardShift;
        _targetPosition = ClampToArenaBounds(_targetPosition + move);
        GlobalPosition = _targetPosition;
    }

    private void UpdatePositionAndZoom(float unscaledDt)
    {
        float posAlpha = 1f - MathF.Exp(-PanSmoothSpeed * unscaledDt);
        if (GlobalPosition.DistanceSquaredTo(_targetPosition) > 1e-6f)
            GlobalPosition = GlobalPosition.Lerp(_targetPosition, posAlpha);
        else
            GlobalPosition = _targetPosition;

        float zoomAlpha = 1f - MathF.Exp(-ZoomSmoothSpeed * unscaledDt);
        if (MathF.Abs(_camera.Size - _targetOrthoSize) > 1e-4f)
            _camera.Size = Mathf.Clamp(Mathf.Lerp(_camera.Size, _targetOrthoSize, zoomAlpha), MinOrthoSize, MaxOrthoSize);
        else
            _camera.Size = _targetOrthoSize;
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
        float maxOffset = MathF.Max(0.45f, _camera.Size * 0.032f);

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
        float limit = plateSize * 0.85f + 18.0f;
        return new Vector3(
            Mathf.Clamp(pos.X, -limit, limit),
            Mathf.Clamp(pos.Y, -4.0f, MaxSliceLayer * GridLayerHeightMeters + 10.0f),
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
