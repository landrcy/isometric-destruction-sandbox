using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Live 100% Micro-Voxel Sculpting &amp; Material Painting Tool:
/// - Left-click / drag: ADD micro-voxels (extrude organic voxel terrain, walls, ramps, bridges) OR PAINT existing
///   voxels in-place into any material (Wood, Brick, Concrete, Steel, Glass, Grass, Stone)!
/// - Right-click / drag: CARVE / chisel away static micro-voxels cleanly (with gravity detachment when severing supports!).
/// - Works seamlessly during Freeze Time (ProcessMode.Always) with 100% lossless Time Rewind!
/// </summary>
public partial class SculptTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Sculpt;

    private const uint RayMask = PhysicsLayers.Baseplate | PhysicsLayers.StaticStructure;

    private bool _active;
    private bool _leftHeld;
    private bool _rightHeld;
    private float _strokeCooldown;

    private SculptBrushMode _primaryMode = SculptBrushMode.Add; // Add or Paint (RMB always Carves!)
    private int _brushSizeTier = 1; // 0=Small (0.375m), 1=Medium (0.625m), 2=Large (1.00m)

    private MeshInstance3D? _previewCube;
    private BoxMesh? _previewBoxMesh;
    private StandardMaterial3D? _previewMat;

    public SculptBrushMode PrimaryMode => _primaryMode;
    public int BrushSizeTier => _brushSizeTier;
    public int BrushSizeIndex => _brushSizeTier;
    public float CurrentRadiusMeters => ContraptionMath.GetSculptBrushRadius(_brushSizeTier);

    public void SetMode(SculptBrushMode mode)
    {
        _primaryMode = mode == SculptBrushMode.Paint ? SculptBrushMode.Paint : SculptBrushMode.Add;
        SandboxServices.Instance?.Audio?.PlayUiClick(_primaryMode == SculptBrushMode.Paint ? 1.18f : 1.02f);
        UpdateStatusHint();
    }

    public void SetBrushSizeIndex(int index)
    {
        _brushSizeTier = Math.Clamp(index, 0, ContraptionMath.SculptBrushRadiiMeters.Length - 1);
        SandboxServices.Instance?.Audio?.PlayUiClick(0.95f + _brushSizeTier * 0.12f);
        UpdateStatusHint();
    }

    public override void _EnterTree()
    {
        Name = "SculptTool";
        ProcessMode = ProcessModeEnum.Always;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
    }

    public override void _Ready()
    {
        BuildPreviewCube();
    }

    public void OnActivated()
    {
        _active = true;
        _leftHeld = false;
        _rightHeld = false;
        UpdateStatusHint();
    }

    public void OnDeactivated()
    {
        _active = false;
        _leftHeld = false;
        _rightHeld = false;
        if (_previewCube != null) _previewCube.Visible = false;
    }

    public void ClearActiveState()
    {
        _leftHeld = false;
        _rightHeld = false;
        if (_previewCube != null) _previewCube.Visible = false;
    }

    public void SetPrimaryMode(SculptBrushMode mode)
    {
        _primaryMode = mode == SculptBrushMode.Paint ? SculptBrushMode.Paint : SculptBrushMode.Add;
        UpdateStatusHint();
    }

    public void SetBrushSizeTier(int tier)
    {
        _brushSizeTier = Math.Clamp(tier, 0, ContraptionMath.SculptBrushRadiiMeters.Length - 1);
        UpdateStatusHint();
    }

    private void UpdateStatusHint()
    {
        string modeStr = _primaryMode == SculptBrushMode.Paint ? "PAINT MATERIAL" : "ADD VOXELS";
        string sizeStr = _brushSizeTier switch { 0 => "Small", 2 => "Large", _ => "Medium" };
        SandboxServices.Instance?.NotifyStatusToast($"Voxel Sculpt ({modeStr} · {sizeStr}): LMB drag · RMB Carve · R toggle Add/Paint · B size");
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_active) return;
        var services = SandboxServices.Instance;
        if (services == null || services.TimeRewind is { IsRewinding: true })
            return;

        if (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed)
        {
            if (key.PhysicalKeycode == Key.R)
            {
                SetPrimaryMode(_primaryMode == SculptBrushMode.Add ? SculptBrushMode.Paint : SculptBrushMode.Add);
                services.Audio?.PlayUiClick(1.12f);
                GetViewport()?.SetInputAsHandled();
                return;
            }
            if (key.PhysicalKeycode == Key.B)
            {
                SetBrushSizeTier((_brushSizeTier + 1) % ContraptionMath.SculptBrushRadiiMeters.Length);
                services.Audio?.PlayUiClick(1.06f);
                GetViewport()?.SetInputAsHandled();
                return;
            }
        }

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed && !pointerOverUi)
                {
                    _leftHeld = true;
                    _strokeCooldown = 0f;
                    ApplyStrokeAtCursor(camera, _primaryMode);
                    GetViewport()?.SetInputAsHandled();
                }
                else if (!mb.Pressed)
                {
                    _leftHeld = false;
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                if (mb.Pressed && !pointerOverUi)
                {
                    _rightHeld = true;
                    _strokeCooldown = 0f;
                    ApplyStrokeAtCursor(camera, SculptBrushMode.Carve);
                    GetViewport()?.SetInputAsHandled();
                }
                else if (!mb.Pressed)
                {
                    _rightHeld = false;
                }
            }
        }
    }

    public void Tick(float delta, Camera3D camera, bool pointerOverUi)
    {
        if (!_active || pointerOverUi || SandboxServices.Instance?.SuppressToolHoverPreviews == true)
        {
            if (_previewCube != null) _previewCube.Visible = false;
            return;
        }

        if (TryRaycast(camera, out Vector3 hitPos, out Vector3 hitNormal))
        {
            float rad = CurrentRadiusMeters;
            SculptBrushMode activeMode = _rightHeld ? SculptBrushMode.Carve : _primaryMode;
            Vector3 center = ComputeBrushCenter(hitPos, hitNormal, activeMode, rad);
            UpdatePreview(center, rad, activeMode);

            if (_leftHeld || _rightHeld)
            {
                _strokeCooldown -= delta;
                if (_strokeCooldown <= 0f)
                {
                    _strokeCooldown = 0.065f;
                    ApplyStrokeAtCursor(camera, activeMode);
                }
            }
        }
        else if (_previewCube != null)
        {
            _previewCube.Visible = false;
        }
    }

    public void TickPhysics(float delta, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Deterministic showcase helper: applies a voxel sculpt Add, Carve, or Paint stroke at a world position.
    /// </summary>
    public int ScriptedSculptAt(Vector3 worldPos, SculptBrushMode mode, VoxelMaterial mat, float radiusMeters = 0.72f)
    {
        var services = SandboxServices.Instance;
        if (services?.Structural is not IVoxelSandboxEngine voxel)
            return 0;

        int modified = voxel.ApplySculptBrush(worldPos, radiusMeters, mode, mat);
        if (modified > 0)
            services.Audio?.PlaySculptPulse(worldPos, mode);
        return modified;
    }

    private void ApplyStrokeAtCursor(Camera3D camera, SculptBrushMode mode)
    {
        var services = SandboxServices.Instance;
        if (services?.Structural is not IVoxelSandboxEngine voxel)
            return;
        if (!TryRaycast(camera, out Vector3 hitPos, out Vector3 hitNormal))
            return;

        float rad = CurrentRadiusMeters;
        Vector3 center = ComputeBrushCenter(hitPos, hitNormal, mode, rad);
        VoxelMaterial mat = PlaceWeldMath.ParseVoxelMaterial(services.SelectedMaterialId);

        int modified = voxel.ApplySculptBrush(center, rad, mode, mat);
        if (modified > 0)
            services.Audio?.PlaySculptPulse(center, mode);
    }

    private static Vector3 ComputeBrushCenter(Vector3 hitPos, Vector3 hitNormal, SculptBrushMode mode, float radius)
    {
        return mode switch
        {
            SculptBrushMode.Add => hitPos + hitNormal * (radius * 0.48f),
            SculptBrushMode.Carve => hitPos - hitNormal * (radius * 0.35f),
            _ => hitPos - hitNormal * 0.12f
        };
    }

    private bool TryRaycast(Camera3D cam, out Vector3 hitPos, out Vector3 hitNormal)
    {
        hitPos = Vector3.Zero;
        hitNormal = Vector3.Up;
        Viewport? vp = GetViewport();
        if (vp == null) return false;
        Vector2 m = vp.GetMousePosition();
        Vector3 ro = cam.ProjectRayOrigin(m);
        Vector3 rd = cam.ProjectRayNormal(m);
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(PhysicsRayQueryParameters3D.Create(ro, ro + rd * 500f, RayMask));
        if (hit.Count > 0)
        {
            hitPos = hit["position"].AsVector3();
            hitNormal = hit["normal"].AsVector3();
            return true;
        }
        return false;
    }

    private void BuildPreviewCube()
    {
        _previewBoxMesh = new BoxMesh { Size = Vector3.One };
        _previewMat = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.22f, 0.92f, 0.56f, 0.34f),
            EmissionEnabled = true,
            Emission = new Color(0.22f, 0.92f, 0.56f, 1.0f),
            EmissionEnergyMultiplier = 0.85f,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };
        _previewCube = new MeshInstance3D
        {
            Name = "VoxelSculptPreview",
            Mesh = _previewBoxMesh,
            MaterialOverride = _previewMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_previewCube);
    }

    private void UpdatePreview(Vector3 center, float radius, SculptBrushMode mode)
    {
        if (_previewCube == null || _previewBoxMesh == null || _previewMat == null) return;
        _previewBoxMesh.Size = Vector3.One * (radius * 2.0f);
        _previewCube.GlobalPosition = center;
        Color c = mode switch
        {
            SculptBrushMode.Carve => new Color(0.96f, 0.28f, 0.24f, 0.36f),
            SculptBrushMode.Paint => new Color(0.24f, 0.80f, 1.0f, 0.38f),
            _ => new Color(0.22f, 0.92f, 0.56f, 0.36f)
        };
        _previewMat.AlbedoColor = c;
        _previewMat.Emission = new Color(c.R, c.G, c.B, 1.0f);
        _previewCube.Visible = true;
    }
}
