using System;
using System.Collections.Generic;
using System.IO;
using DestructionSandbox.Camera;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Building;

/// <summary>
/// Live Physics Building controller with instant structural stress-check snap,
/// Layer 1+2-only raycasting (ignoring fallen rubble/shards/props), elevation drop-lines
/// and ground footprint rings, Jenga right-click pullout, multi-piece blueprint stamping,
/// and interactive prop placement.
/// </summary>
public partial class LiveBuildController : Node3D, IBuildController
{
    public const float GridSizeMeters = 2.0f;

    // Layer 1 = Baseplate (bit 0), Layer 2 = StaticStructure (bit 1).
    // Explicitly ignores Layers 3/4/5 (CompoundIsland, VoronoiShard, InteractiveProp).
    private const uint BaseplateLayerBit = 1u << 0;
    private const uint StaticStructureLayerBit = 1u << 1;
    private const uint BuildSurfaceMask = BaseplateLayerBit | StaticStructureLayerBit;

    private const string GhostShaderPath = "res://assets/shaders/ghost_preview.gdshader";
    private const float RayLengthMeters = 900.0f;
    private const float GroundGuideY = 0.035f;

    private static readonly string[] MaterialHotkeys = ["wood", "brick", "concrete", "steel", "glass"];

    private readonly record struct MeshPart(Mesh Mesh, Transform3D LocalTransform);

    private readonly Dictionary<string, List<MeshPart>> _pieceMeshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<MeshPart>> _propMeshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<StabilityPreviewState, Material> _ghostMaterials = new();

    private Node3D _singleGhostRoot = null!;
    private Node3D _blueprintGhostRoot = null!;
    private Node3D _propGhostRoot = null!;
    private MeshInstance3D _guideMeshInstance = null!;
    private ImmediateMesh _guideMesh = null!;
    private StandardMaterial3D _guideMaterial = null!;

    private string _builtSinglePieceId = string.Empty;
    private string _builtPropId = string.Empty;

    private BlueprintDocument? _activeBlueprint;
    private BlueprintDocument? _builtBlueprintRef;
    private int _builtBlueprintRotY = -1;
    private string _lastObservedSelectedBlueprintName = string.Empty;
    private bool _hasExplicitBlueprint;

    private bool _hasValidTarget;
    private GridPos _hoverCell;
    private Vector3 _hoverPropWorldPos;
    private StabilityPreviewState _currentPreviewState = StabilityPreviewState.Stable;
    private float _currentLoadRatio;

    private bool _hasPointerMovedInViewport;
    private bool _pointerInsideWindow = true;

    // Cached guide draw signature to avoid redundant ImmediateMesh rebuilds.
    private SandboxMode _lastGuideMode = (SandboxMode)(-1);
    private GridPos _lastGuideCell = new(int.MinValue, int.MinValue, int.MinValue);
    private Vector3 _lastGuidePropPos = new(float.NaN, float.NaN, float.NaN);
    private int _lastGuideRotY = -1;
    private StabilityPreviewState _lastGuideState = (StabilityPreviewState)(-1);
    private string _lastGuideId = string.Empty;
    private bool _lastGuideVisible;

    public override void _EnterTree()
    {
        if (string.IsNullOrEmpty(Name))
            Name = "LiveBuildController";
        ProcessMode = ProcessModeEnum.Always;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
    }

    public override void _Ready()
    {
        BuildSceneNodes();
        RebuildGhostMaterials();

        var services = SandboxServices.Instance;
        if (services != null)
        {
            services.Builder = this;
            services.ModeChanged += OnModeChanged;
            services.CatalogChanged += OnCatalogChanged;
            _lastObservedSelectedBlueprintName = services.SelectedBlueprintName;
        }

        Window? win = GetWindow();
        if (win != null)
        {
            win.MouseExited += OnWindowMouseExited;
            win.MouseEntered += OnWindowMouseEntered;
        }

        HideAllGhosts();
    }

    public override void _ExitTree()
    {
        var services = SandboxServices.Instance;
        if (services != null)
        {
            if (ReferenceEquals(services.Builder, this))
                services.Builder = null;
            services.ModeChanged -= OnModeChanged;
            services.CatalogChanged -= OnCatalogChanged;
        }

        Window? win = GetWindow();
        if (win != null)
        {
            win.MouseExited -= OnWindowMouseExited;
            win.MouseEntered -= OnWindowMouseEntered;
        }
    }

    private void OnWindowMouseExited()
    {
        _pointerInsideWindow = false;
        HideAllGhosts();
    }

    private void OnWindowMouseEntered()
    {
        _pointerInsideWindow = true;
    }

    public override void _Notification(int what)
    {
        if (what == (int)NotificationApplicationFocusOut)
        {
            _pointerInsideWindow = false;
            HideAllGhosts();
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (@event is InputEventMouseMotion mm)
        {
            Viewport? vp = GetViewport();
            if (vp != null && vp.GetVisibleRect().HasPoint(mm.Position))
            {
                _hasPointerMovedInViewport = true;
                _pointerInsideWindow = true;
            }
        }
    }

    public void SetPreviewBlueprint(BlueprintDocument? doc)
    {
        _activeBlueprint = doc;
        _hasExplicitBlueprint = doc != null;
        _builtBlueprintRef = null;
        _builtBlueprintRotY = -1;
        InvalidateGuideCache();

        if (SandboxServices.Instance != null && doc != null && !string.IsNullOrWhiteSpace(doc.Name))
        {
            SandboxServices.Instance.SelectedBlueprintName = doc.Name;
            _lastObservedSelectedBlueprintName = doc.Name;
        }
    }

    public void RefreshMaterials()
    {
        RebuildGhostMaterials();
        _pieceMeshCache.Clear();
        _propMeshCache.Clear();
        _builtSinglePieceId = string.Empty;
        _builtPropId = string.Empty;
        _builtBlueprintRef = null;
        _builtBlueprintRotY = -1;
        InvalidateGuideCache();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        var services = SandboxServices.Instance;
        if (services == null) return;

        SandboxMode mode = services.ActiveMode;
        if (mode == SandboxMode.Tool)
            return;

        if (mode == SandboxMode.Build && services.PlaceWeldSubMode)
            return;

        if (@event is InputEventKey keyEvent && keyEvent.Pressed && !keyEvent.Echo)
        {
            if (IsTextInputFocused())
                return;

            if (keyEvent.IsActionPressed("piece_rotate", allowEcho: false) ||
                (!InputMap.HasAction("piece_rotate") && keyEvent.PhysicalKeycode == Key.R))
            {
                services.BuildRotY = ((services.BuildRotY + 1) % 4 + 4) % 4;
                services.Audio?.PlayUiClick(1.18f);
                InvalidateGuideCache();
                GetViewport()?.SetInputAsHandled();
                return;
            }

            if (mode == SandboxMode.Build && !keyEvent.CtrlPressed && !keyEvent.AltPressed && !keyEvent.MetaPressed)
            {
                int matIdx = keyEvent.PhysicalKeycode switch
                {
                    Key.Key1 => 0,
                    Key.Key2 => 1,
                    Key.Key3 => 2,
                    Key.Key4 => 3,
                    Key.Key5 => 4,
                    _ => -1
                };

                if (matIdx >= 0 && matIdx < MaterialHotkeys.Length)
                {
                    services.SelectedMaterialId = MaterialHotkeys[matIdx];
                    services.Audio?.PlayUiClick(1.04f + matIdx * 0.03f);
                    InvalidateGuideCache();
                    GetViewport()?.SetInputAsHandled();
                    return;
                }
            }
        }
        else if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (IsPointerOverUi())
                return;

            if (services.TimeRewind is { IsRewinding: true })
                return;

            _hasPointerMovedInViewport = true;
            _pointerInsideWindow = true;

            if (mb.ButtonIndex == MouseButton.Left)
            {
                HandlePrimaryClick(services, mode);
                GetViewport()?.SetInputAsHandled();
            }
            else if (mb.ButtonIndex == MouseButton.Right && mode == SandboxMode.Build)
            {
                HandleRightClickRemove(services);
                GetViewport()?.SetInputAsHandled();
            }
        }
    }

    public override void _Process(double delta)
    {
        var services = SandboxServices.Instance;
        if (services == null || services.ActiveMode == SandboxMode.Tool || (services.ActiveMode == SandboxMode.Build && services.PlaceWeldSubMode))
        {
            HideAllGhosts();
            if (_voxelPlaceGhost != null) _voxelPlaceGhost.Visible = false;
            return;
        }

        if (!_hasPointerMovedInViewport || !_pointerInsideWindow || !IsPointerInsideViewport())
        {
            HideAllGhosts();
            return;
        }

        if (services.TimeRewind is { IsRewinding: true } || IsPointerOverUi())
        {
            HideAllGhosts();
            return;
        }

        Camera3D? cam = services.Camera?.Camera ?? GetViewport()?.GetCamera3D();
        if (cam == null || !IsInstanceValid(cam))
        {
            HideAllGhosts();
            return;
        }

        switch (services.ActiveMode)
        {
            case SandboxMode.Build:
                UpdateBuildPreview(services, cam);
                break;
            case SandboxMode.PrebuiltStamp:
                UpdateBlueprintPreview(services, cam);
                break;
            case SandboxMode.PropPlace:
                UpdatePropPreview(services, cam);
                break;
            default:
                HideAllGhosts();
                break;
        }
    }

    private MeshInstance3D? _voxelPlaceGhost;
    private BoxMesh? _voxelPlaceGhostBox;
    private StandardMaterial3D? _voxelPlaceGhostMat;

    private void EnsureVoxelPlaceGhost()
    {
        if (_voxelPlaceGhost != null) return;
        _voxelPlaceGhostBox = new BoxMesh { Size = Vector3.One };
        _voxelPlaceGhostMat = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.22f, 0.86f, 1.0f, 0.36f),
            EmissionEnabled = true,
            Emission = new Color(0.18f, 0.78f, 1.0f, 1.0f),
            EmissionEnergyMultiplier = 0.75f,
            Roughness = 0.45f,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };
        _voxelPlaceGhost = new MeshInstance3D
        {
            Name = "VoxelPlaceGhostBox",
            Mesh = _voxelPlaceGhostBox,
            MaterialOverride = _voxelPlaceGhostMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_voxelPlaceGhost);
    }

    private bool TryRaycastVoxelPlaceSurface(
        SandboxServices services,
        Camera3D cam,
        out Vector3 hitPos,
        out Vector3 hitNormal,
        out GodotObject? collider)
    {
        const uint placeMask = BaseplateLayerBit | StaticStructureLayerBit | (1u << 2) | (1u << 4);
        if (TryRaycastScene(services, cam, placeMask, out hitPos, out hitNormal, out collider))
            return true;

        Viewport? vp = GetViewport();
        if (vp != null)
        {
            Vector2 m = vp.GetMousePosition();
            Vector3 ro = cam.ProjectRayOrigin(m);
            Vector3 rd = cam.ProjectRayNormal(m);
            if (MathF.Abs(rd.Y) > 1e-4f)
            {
                float t = -ro.Y / rd.Y;
                if (t > 0.1f && t < RayLengthMeters)
                {
                    hitPos = ro + rd * t;
                    hitPos.Y = 0f;
                    hitNormal = Vector3.Up;
                    collider = null;
                    return true;
                }
            }
        }
        hitPos = Vector3.Zero;
        hitNormal = Vector3.Up;
        collider = null;
        return false;
    }

    private void UpdateBuildPreview(SandboxServices services, Camera3D cam)
    {
        _blueprintGhostRoot.Visible = false;
        _propGhostRoot.Visible = false;

        if (services.Structural is IVoxelSandboxEngine)
        {
            _singleGhostRoot.Visible = false;
            SetGuideVisible(false);
            EnsureVoxelPlaceGhost();

            if (!TryRaycastVoxelPlaceSurface(services, cam, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? collider))
            {
                _hasValidTarget = false;
                if (_voxelPlaceGhost != null) _voxelPlaceGhost.Visible = false;
                return;
            }

            PlaceableItemKind kind = services.SelectedPlaceItem;
            int rotY = NormalizeRotY(services.BuildRotY);
            bool hitDynamic = collider is RigidBody3D;
            bool snap = !hitDynamic && !services.PlaceAsDynamic && DestructionSandbox.Tools.PlaceWeldMath.IsStructuralVoxelItem(kind);
            System.Numerics.Vector3 snappedNum = DestructionSandbox.Tools.PlaceWeldMath.SnapPlacementPosition(
                new System.Numerics.Vector3(hitPos.X, hitPos.Y, hitPos.Z),
                new System.Numerics.Vector3(hitNormal.X, hitNormal.Y, hitNormal.Z),
                kind,
                rotY,
                snap);
            System.Numerics.Vector3 sizeNum = DestructionSandbox.Tools.PlaceWeldMath.GetItemSizeMeters(kind, rotY);

            _hasValidTarget = true;
            _hoverPropWorldPos = new Vector3(snappedNum.X, snappedNum.Y, snappedNum.Z);

            if (_voxelPlaceGhost != null && _voxelPlaceGhostBox != null && _voxelPlaceGhostMat != null)
            {
                _voxelPlaceGhostBox.Size = new Vector3(sizeNum.X, sizeNum.Y, sizeNum.Z);
                _voxelPlaceGhost.GlobalPosition = _hoverPropWorldPos + new Vector3(0f, sizeNum.Y * 0.5f, 0f);
                bool willBeDynamic = services.PlaceAsDynamic || hitDynamic || DestructionSandbox.Tools.PlaceWeldMath.IsPropItem(kind);
                Color tint = willBeDynamic
                    ? new Color(1.0f, 0.72f, 0.22f, 0.38f)
                    : new Color(0.22f, 0.88f, 1.0f, 0.36f);
                _voxelPlaceGhostMat.AlbedoColor = tint;
                _voxelPlaceGhostMat.Emission = new Color(tint.R, tint.G, tint.B, 1.0f);
                _voxelPlaceGhost.Visible = true;
            }
            return;
        }

        if (_voxelPlaceGhost != null) _voxelPlaceGhost.Visible = false;

        if (!TryResolveBuildGridCell(services, cam, out GridPos cell))
        {
            _hasValidTarget = false;
            _singleGhostRoot.Visible = false;
            SetGuideVisible(false);
            return;
        }

        _hasValidTarget = true;
        _hoverCell = cell;

        string pieceId = string.IsNullOrWhiteSpace(services.SelectedPieceId) ? "wall" : services.SelectedPieceId;
        string matId = string.IsNullOrWhiteSpace(services.SelectedMaterialId) ? "concrete" : services.SelectedMaterialId;
        int legacyRotY = NormalizeRotY(services.BuildRotY);

        if (services.Structural != null)
        {
            _currentPreviewState = services.Structural.PreviewPlacement(cell, legacyRotY, pieceId, matId, out _currentLoadRatio);
        }
        else
        {
            _currentPreviewState = StabilityPreviewState.Stable;
            _currentLoadRatio = 0f;
        }

        EnsureSingleGhostMesh(services, pieceId);
        ApplyGhostMaterialRecursive(_singleGhostRoot, GetGhostMaterial(_currentPreviewState));

        Vector3 worldBase = ToGodot(cell.ToWorldBase(GridSizeMeters));
        _singleGhostRoot.Position = worldBase;
        _singleGhostRoot.Rotation = new Vector3(0f, RotYToRadians(legacyRotY), 0f);
        _singleGhostRoot.Visible = true;

        UpdateBuildGuides(cell, worldBase, _currentPreviewState, pieceId, legacyRotY);
    }

    private void UpdateBlueprintPreview(SandboxServices services, Camera3D cam)
    {
        _singleGhostRoot.Visible = false;
        _propGhostRoot.Visible = false;

        SyncSelectedBlueprint(services);
        if (_activeBlueprint == null || _activeBlueprint.Pieces.Count == 0)
        {
            _hasValidTarget = false;
            _blueprintGhostRoot.Visible = false;
            SetGuideVisible(false);
            return;
        }

        if (!TryResolveBuildGridCell(services, cam, out GridPos originCell))
        {
            _hasValidTarget = false;
            _blueprintGhostRoot.Visible = false;
            SetGuideVisible(false);
            return;
        }

        _hasValidTarget = true;
        _hoverCell = originCell;
        int rotY = NormalizeRotY(services.BuildRotY);

        _currentPreviewState = EvaluateBlueprintPlacement(services, _activeBlueprint, originCell, rotY);
        _currentLoadRatio = _currentPreviewState == StabilityPreviewState.WillCollapse ? 1.1f : 0.25f;

        EnsureBlueprintGhostMeshes(services, _activeBlueprint, rotY);
        ApplyGhostMaterialRecursive(_blueprintGhostRoot, GetGhostMaterial(_currentPreviewState));

        Vector3 worldOrigin = ToGodot(originCell.ToWorldBase(GridSizeMeters));
        _blueprintGhostRoot.Position = worldOrigin;
        _blueprintGhostRoot.Rotation = Vector3.Zero; // Individual entries are rotated in grid space to match BlueprintIO.
        _blueprintGhostRoot.Visible = true;

        UpdateBlueprintGuides(_activeBlueprint, originCell, worldOrigin, rotY, _currentPreviewState);
    }

    private void UpdatePropPreview(SandboxServices services, Camera3D cam)
    {
        _singleGhostRoot.Visible = false;
        _blueprintGhostRoot.Visible = false;

        if (!TryResolvePropWorldPos(services, cam, out Vector3 worldPos))
        {
            _hasValidTarget = false;
            _propGhostRoot.Visible = false;
            SetGuideVisible(false);
            return;
        }

        _hasValidTarget = true;
        _hoverPropWorldPos = worldPos;
        _currentPreviewState = StabilityPreviewState.Stable;
        _currentLoadRatio = 0f;

        string propId = string.IsNullOrWhiteSpace(services.SelectedPropId) ? "fuel_tank" : services.SelectedPropId;
        int rotY = NormalizeRotY(services.BuildRotY);

        EnsurePropGhostMesh(services, propId);
        ApplyGhostMaterialRecursive(_propGhostRoot, GetGhostMaterial(StabilityPreviewState.Stable));

        _propGhostRoot.Position = worldPos;
        _propGhostRoot.Rotation = new Vector3(0f, RotYToRadians(rotY), 0f);
        _propGhostRoot.Visible = true;

        PropSpec spec = services.Catalog.GetProp(propId);
        UpdatePropGuides(worldPos, spec, rotY);
    }

    private void HandlePrimaryClick(SandboxServices services, SandboxMode mode)
    {
        Camera3D? cam = services.Camera?.Camera ?? GetViewport()?.GetCamera3D();
        if (cam == null || !IsInstanceValid(cam)) return;

        int rotY = NormalizeRotY(services.BuildRotY);

        if (mode == SandboxMode.Build)
        {
            if (services.Structural is IVoxelSandboxEngine voxel)
            {
                if (!TryRaycastVoxelPlaceSurface(services, cam, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? collider))
                    return;

                PlaceableItemKind kind = services.SelectedPlaceItem;
                bool hitDynamic = collider is RigidBody3D;
                bool asDynamic = services.PlaceAsDynamic || hitDynamic;
                bool snap = !asDynamic && DestructionSandbox.Tools.PlaceWeldMath.IsStructuralVoxelItem(kind);
                System.Numerics.Vector3 snappedNum = DestructionSandbox.Tools.PlaceWeldMath.SnapPlacementPosition(
                    new System.Numerics.Vector3(hitPos.X, hitPos.Y, hitPos.Z),
                    new System.Numerics.Vector3(hitNormal.X, hitNormal.Y, hitNormal.Z),
                    kind,
                    rotY,
                    snap);
                Vector3 placePos = new(snappedNum.X, snappedNum.Y, snappedNum.Z);
                var mat = DestructionSandbox.Tools.PlaceWeldMath.ParseVoxelMaterial(services.SelectedMaterialId);

                int count = voxel.StampPlaceableVoxelItem(kind, mat, placePos, rotY, asDynamic, out _);
                if (count > 0)
                {
                    services.Audio?.PlayBuildSnap(overloaded: false);
                    string dynTag = (asDynamic || DestructionSandbox.Tools.PlaceWeldMath.IsPropItem(kind)) ? "Dynamic" : "Static";
                    services.NotifyStatusToast($"Placed {DestructionSandbox.Tools.PlaceWeldMath.GetItemLabel(kind)} ({dynTag}) · Click Weld to join objects");
                }
                else
                {
                    services.Audio?.PlayUiClick(0.55f);
                }
                return;
            }

            if (services.Structural == null) return;
            if (!TryResolveBuildGridCell(services, cam, out GridPos cell)) return;

            string pieceId = string.IsNullOrWhiteSpace(services.SelectedPieceId) ? "wall" : services.SelectedPieceId;
            string matId = string.IsNullOrWhiteSpace(services.SelectedMaterialId) ? "concrete" : services.SelectedMaterialId;

            StabilityPreviewState state = services.Structural.PreviewPlacement(cell, rotY, pieceId, matId, out float loadRatio);
            if (state == StabilityPreviewState.Blocked)
            {
                services.Audio?.PlayUiClick(0.55f);
                return;
            }

            int placedId = services.Structural.PlacePiece(cell, rotY, pieceId, matId, runStressCheck: true);
            if (placedId >= 0)
            {
                bool overloaded = state == StabilityPreviewState.WillCollapse || loadRatio >= 0.95f;
                services.Audio?.PlayBuildSnap(overloaded);
                InvalidateGuideCache();
            }
            else
            {
                services.Audio?.PlayUiClick(0.55f);
            }
            return;
        }

        if (mode == SandboxMode.PrebuiltStamp)
        {
            SyncSelectedBlueprint(services);
            if (_activeBlueprint == null || services.Structural == null) return;
            if (!TryResolveBuildGridCell(services, cam, out GridPos originCell)) return;

            StabilityPreviewState state = EvaluateBlueprintPlacement(services, _activeBlueprint, originCell, rotY);
            if (state == StabilityPreviewState.Blocked)
            {
                services.Audio?.PlayUiClick(0.55f);
                return;
            }

            services.Structural.StampBlueprint(_activeBlueprint, originCell, rotY, clearFirst: false);

            if (services.Props != null && _activeBlueprint.Props.Count > 0)
            {
                Vector3 originWorld = ToGodot(originCell.ToWorldBase(GridSizeMeters));
                float rotOffsetDeg = RotYToDegrees(rotY);
                foreach (var prop in _activeBlueprint.Props)
                {
                    if (string.Equals(prop.Prop, "explosive_barrel", StringComparison.OrdinalIgnoreCase))
                        continue;
                    Vector3 localPos = new(
                        prop.Pos.Length > 0 ? prop.Pos[0] : 0f,
                        prop.Pos.Length > 1 ? prop.Pos[1] : 0f,
                        prop.Pos.Length > 2 ? prop.Pos[2] : 0f
                    );
                    Vector3 worldPropPos = originWorld + RotateVectorXZ(localPos, rotY);
                    services.Props.SpawnProp(prop.Prop, worldPropPos, prop.RotDeg + rotOffsetDeg);
                }
            }

            bool overloaded = state == StabilityPreviewState.WillCollapse;
            services.Audio?.PlayBuildSnap(overloaded);
            InvalidateGuideCache();
            return;
        }

        if (mode == SandboxMode.PropPlace)
        {
            if (!TryResolvePropWorldPos(services, cam, out Vector3 worldPos)) return;

            string propId = string.IsNullOrWhiteSpace(services.SelectedPropId) ? "fuel_tank" : services.SelectedPropId;
            if (propId.StartsWith("vehicle_", StringComparison.OrdinalIgnoreCase) &&
                services.Structural is IVoxelSandboxEngine voxelEngine)
            {
                voxelEngine.StampVoxelVehicle(propId, worldPos, RotYToDegrees(rotY), spawnEmbeddedFuelCores: true);
                services.Audio?.PlayBuildSnap(overloaded: false);
                return;
            }

            if (services.Props == null) return;
            services.Props.SpawnProp(propId, worldPos, RotYToDegrees(rotY));
            services.Audio?.PlayBuildSnap(overloaded: false);
        }
    }

    private void HandleRightClickRemove(SandboxServices services)
    {
        if (services.Structural == null) return;

        Camera3D? cam = services.Camera?.Camera ?? GetViewport()?.GetCamera3D();
        if (cam == null || !IsInstanceValid(cam)) return;

        if (services.Structural is IVoxelSandboxEngine voxel)
        {
            const uint eraseMask = StaticStructureLayerBit | (1u << 2) | (1u << 4);
            if (!TryRaycastScene(services, cam, eraseMask, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? hitCol))
                return;

            if (hitCol is RigidBody3D rb && IsInstanceValid(rb))
            {
                rb.QueueFree();
                services.Audio?.PlayUiClick(0.78f);
                services.NotifyStatusToast("Removed placed object");
                return;
            }

            int erased = voxel.EraseStaticVoxelBox(hitPos - hitNormal * 0.14f, 0.52f);
            if (erased > 0)
            {
                services.Audio?.PlayUiClick(0.82f);
            }
            return;
        }

        if (!TryRaycastScene(services, cam, StaticStructureLayerBit, out Vector3 sHitPos, out Vector3 sHitNormal, out GodotObject? collider))
            return;

        int nodeId = ResolveHitNodeId(services.Structural, sHitPos, sHitNormal, collider);
        if (nodeId < 0)
            return;

        if (services.Structural.RemovePiece(nodeId, runStressCheck: true))
        {
            services.Audio?.PlayUiClick(0.82f);
            InvalidateGuideCache();
        }
    }

    private bool TryResolveBuildGridCell(SandboxServices services, Camera3D cam, out GridPos cell)
    {
        cell = default;
        Viewport? vp = GetViewport();
        if (vp == null) return false;

        Vector2 mousePos = vp.GetMousePosition();
        Vector3 rayOrigin = cam.ProjectRayOrigin(mousePos);
        Vector3 rayDir = cam.ProjectRayNormal(mousePos);

        int sliceLayer = services.Camera?.ActiveSliceLayer ?? IsoCameraRig.SliceShowAll;
        if (sliceLayer >= 0 && sliceLayer < IsoCameraRig.SliceShowAll)
        {
            // Horizontal slice plane at ActiveSliceLayer * 2.0m.
            float planeY = sliceLayer * GridSizeMeters;
            var plane = new Plane(Vector3.Up, planeY);
            Vector3? intersect = plane.IntersectsRay(rayOrigin, rayDir);
            if (!intersect.HasValue)
                return false;

            Vector3 p = intersect.Value;
            cell = new GridPos(
                (int)MathF.Round(p.X / GridSizeMeters),
                Math.Max(0, sliceLayer),
                (int)MathF.Round(p.Z / GridSizeMeters)
            );
            return IsCellWithinBaseplate(services, cell);
        }

        if (!TryRaycastScene(services, cam, BuildSurfaceMask, out Vector3 hitPos, out Vector3 hitNormal, out GodotObject? collider))
            return false;

        bool hitStaticPiece = collider is CollisionObject3D colObj && (colObj.CollisionLayer & StaticStructureLayerBit) != 0;

        if (hitStaticPiece && services.Structural != null)
        {
            int hitNodeId = ResolveHitNodeId(services.Structural, hitPos, hitNormal, collider);
            if (hitNodeId >= 0 && services.Structural.TryGetNodeInfo(hitNodeId, out GridPos hitCell, out _, out _, out _, out _))
            {
                GridPos step = DominantCardinal(hitNormal);
                cell = new GridPos(hitCell.X + step.X, Math.Max(0, hitCell.Y + step.Y), hitCell.Z + step.Z);
                return IsCellWithinBaseplate(services, cell);
            }

            // Fallback if metadata/node lookup missed: step outward by half a cell along face normal.
            Vector3 offsetPos = hitPos + hitNormal * (GridSizeMeters * 0.5f);
            cell = GridPos.FromWorld(ToNumerics(offsetPos), GridSizeMeters);
            return IsCellWithinBaseplate(services, cell);
        }

        // Baseplate hit: require upward-facing top surface so players never snap to the slab underside/rim.
        if (hitNormal.Y < 0.5f)
            return false;

        Vector3 surfacePos = hitPos + hitNormal * 0.12f;
        cell = GridPos.FromWorld(ToNumerics(surfacePos), GridSizeMeters);
        return IsCellWithinBaseplate(services, cell);
    }

    private bool TryResolvePropWorldPos(SandboxServices services, Camera3D cam, out Vector3 worldPos)
    {
        worldPos = Vector3.Zero;
        if (TryRaycastScene(services, cam, BuildSurfaceMask, out Vector3 hitPos, out Vector3 hitNormal, out _))
        {
            if (hitNormal.Y < 0.25f)
                return false;

            worldPos = hitPos + hitNormal * 0.03f;
            if (worldPos.Y < 0.02f) worldPos.Y = 0.02f;
            return IsWorldPosWithinBaseplate(services, worldPos, marginMeters: 0.35f);
        }

        int sliceLayer = services.Camera?.ActiveSliceLayer ?? IsoCameraRig.SliceShowAll;
        if (sliceLayer >= 0 && sliceLayer < IsoCameraRig.SliceShowAll)
        {
            Viewport? vp = GetViewport();
            if (vp == null) return false;
            Vector2 mousePos = vp.GetMousePosition();
            Vector3 rayOrigin = cam.ProjectRayOrigin(mousePos);
            Vector3 rayDir = cam.ProjectRayNormal(mousePos);
            var plane = new Plane(Vector3.Up, sliceLayer * GridSizeMeters);
            Vector3? intersect = plane.IntersectsRay(rayOrigin, rayDir);
            if (intersect.HasValue && IsWorldPosWithinBaseplate(services, intersect.Value, marginMeters: 0.35f))
            {
                worldPos = intersect.Value + Vector3.Up * 0.03f;
                return true;
            }
        }

        return false;
    }

    private bool TryRaycastScene(
        SandboxServices services,
        Camera3D cam,
        uint collisionMask,
        out Vector3 hitPos,
        out Vector3 hitNormal,
        out GodotObject? collider)
    {
        hitPos = Vector3.Zero;
        hitNormal = Vector3.Up;
        collider = null;

        Viewport? vp = GetViewport();
        World3D? world = GetWorld3D();
        if (vp == null || world == null) return false;

        Vector2 mousePos = vp.GetMousePosition();
        Vector3 rayOrigin = cam.ProjectRayOrigin(mousePos);
        Vector3 rayDir = cam.ProjectRayNormal(mousePos);

        // When Y-layer slicing is active, advance ray start down to the visible slice cutoff
        // so hidden upper floors never intercept raycasts for interior prop placement or removal.
        int sliceLayer = services.Camera?.ActiveSliceLayer ?? IsoCameraRig.SliceShowAll;
        if (sliceLayer >= 0 && sliceLayer < IsoCameraRig.SliceShowAll && rayDir.Y < -1e-4f)
        {
            float sliceCutoffY = (sliceLayer + 1) * GridSizeMeters - IsoCameraRig.SliceCutOffsetMeters;
            if (rayOrigin.Y > sliceCutoffY)
            {
                float tCut = (sliceCutoffY - rayOrigin.Y) / rayDir.Y;
                if (tCut > 0f && tCut < RayLengthMeters)
                    rayOrigin += rayDir * (tCut + 0.01f);
            }
        }

        Vector3 rayEnd = rayOrigin + rayDir * RayLengthMeters;
        var query = PhysicsRayQueryParameters3D.Create(rayOrigin, rayEnd, collisionMask);
        query.CollideWithBodies = true;
        query.CollideWithAreas = false;

        var hit = world.DirectSpaceState.IntersectRay(query);
        if (hit.Count == 0)
            return false;

        hitPos = hit["position"].AsVector3();
        hitNormal = hit["normal"].AsVector3();
        collider = hit["collider"].AsGodotObject();
        return true;
    }

    private static int ResolveHitNodeId(
        IStructuralEngine structural,
        Vector3 hitPos,
        Vector3 hitNormal,
        GodotObject? collider)
    {
        if (collider is Node node)
        {
            if (node.HasMeta("node_id"))
                return node.GetMeta("node_id").AsInt32();

            Node? parent = node.GetParent();
            if (parent != null && parent.HasMeta("node_id"))
                return parent.GetMeta("node_id").AsInt32();
        }

        Vector3 insidePoint = hitPos - hitNormal * 0.05f;
        GridPos candidateCell = GridPos.FromWorld(ToNumerics(insidePoint), GridSizeMeters);
        if (structural.TryGetNodeAt(candidateCell, out int directId))
            return directId;

        return structural.FindNearestNode(insidePoint, maxDistMeters: 1.55f);
    }

    private StabilityPreviewState EvaluateBlueprintPlacement(
        SandboxServices services,
        BlueprintDocument doc,
        GridPos originCell,
        int rotY)
    {
        var structural = services.Structural;
        bool hasGroundAnchor = false;
        bool hasUnsupportedBase = false;

        foreach (var entry in doc.Pieces)
        {
            GridPos local = new(
                entry.Pos.Length > 0 ? entry.Pos[0] : 0,
                entry.Pos.Length > 1 ? entry.Pos[1] : 0,
                entry.Pos.Length > 2 ? entry.Pos[2] : 0
            );
            GridPos worldCell = originCell + BlueprintIO.RotateGridOffset(local, rotY);

            if (!IsCellWithinBaseplate(services, worldCell))
                return StabilityPreviewState.Blocked;

            if (structural != null && structural.TryGetNodeAt(worldCell, out _))
                return StabilityPreviewState.Blocked;

            if (worldCell.Y == 0)
            {
                hasGroundAnchor = true;
            }
            else if (local.Y == 0 && structural != null)
            {
                GridPos below = new(worldCell.X, worldCell.Y - 1, worldCell.Z);
                if (structural.TryGetNodeAt(below, out _))
                    hasGroundAnchor = true;
                else
                    hasUnsupportedBase = true;
            }
        }

        if (!hasGroundAnchor)
            return StabilityPreviewState.WillCollapse;

        return hasUnsupportedBase ? StabilityPreviewState.NearLimit : StabilityPreviewState.Stable;
    }

    private void SyncSelectedBlueprint(SandboxServices services)
    {
        string selectedName = services.SelectedBlueprintName ?? string.Empty;
        if (!string.Equals(selectedName, _lastObservedSelectedBlueprintName, StringComparison.OrdinalIgnoreCase))
        {
            _lastObservedSelectedBlueprintName = selectedName;
            _hasExplicitBlueprint = false;
            _activeBlueprint = null;
            _builtBlueprintRef = null;
        }

        if (_activeBlueprint != null || _hasExplicitBlueprint || string.IsNullOrWhiteSpace(selectedName))
            return;

        string[] candidateDirs =
        [
            services.StarterBlueprintsDir,
            services.UserBlueprintsDir,
            services.UserArenasDir
        ];

        foreach (string dir in candidateDirs)
        {
            string fullPath = Path.Combine(dir, selectedName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? selectedName
                : $"{selectedName}.json");

            BlueprintDocument? loaded = BlueprintIO.LoadFile(fullPath);
            if (loaded != null)
            {
                _activeBlueprint = loaded;
                _builtBlueprintRef = null;
                return;
            }
        }
    }

    private void BuildSceneNodes()
    {
        _singleGhostRoot = new Node3D { Name = "SinglePieceGhost", Visible = false };
        _blueprintGhostRoot = new Node3D { Name = "BlueprintStampGhost", Visible = false };
        _propGhostRoot = new Node3D { Name = "PropPlaceGhost", Visible = false };

        AddChild(_singleGhostRoot);
        AddChild(_blueprintGhostRoot);
        AddChild(_propGhostRoot);

        _guideMesh = new ImmediateMesh();
        _guideMaterial = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            VertexColorUseAsAlbedo = true,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NoDepthTest = false
        };

        _guideMeshInstance = new MeshInstance3D
        {
            Name = "ElevationAndFootprintGuides",
            Mesh = _guideMesh,
            MaterialOverride = _guideMaterial,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_guideMeshInstance);
    }

    private void RebuildGhostMaterials()
    {
        _ghostMaterials.Clear();

        Shader? ghostShader = ResourceLoader.Exists(GhostShaderPath)
            ? ResourceLoader.Load<Shader>(GhostShaderPath)
            : null;

        _ghostMaterials[StabilityPreviewState.Stable] = CreateGhostMaterial(
            ghostShader,
            new Color(0.15f, 0.86f, 0.98f, 1.0f),
            alpha: 0.34f,
            fresnelPower: 2.2f,
            scanlineSpeed: 1.6f,
            pulseSpeed: 2.0f
        );

        _ghostMaterials[StabilityPreviewState.NearLimit] = CreateGhostMaterial(
            ghostShader,
            new Color(0.98f, 0.68f, 0.14f, 1.0f),
            alpha: 0.42f,
            fresnelPower: 2.0f,
            scanlineSpeed: 2.8f,
            pulseSpeed: 4.2f
        );

        _ghostMaterials[StabilityPreviewState.WillCollapse] = CreateGhostMaterial(
            ghostShader,
            new Color(0.96f, 0.20f, 0.18f, 1.0f),
            alpha: 0.48f,
            fresnelPower: 1.8f,
            scanlineSpeed: 4.4f,
            pulseSpeed: 6.8f
        );

        _ghostMaterials[StabilityPreviewState.Blocked] = CreateGhostMaterial(
            ghostShader,
            new Color(0.75f, 0.14f, 0.18f, 1.0f),
            alpha: 0.32f,
            fresnelPower: 2.4f,
            scanlineSpeed: 0.8f,
            pulseSpeed: 1.2f
        );
    }

    private static Material CreateGhostMaterial(
        Shader? ghostShader,
        Color tint,
        float alpha,
        float fresnelPower,
        float scanlineSpeed,
        float pulseSpeed)
    {
        if (ghostShader != null)
        {
            var shaderMat = new ShaderMaterial { Shader = ghostShader };
            shaderMat.SetShaderParameter("u_tint_color", tint);
            shaderMat.SetShaderParameter("u_alpha", alpha);
            shaderMat.SetShaderParameter("u_fresnel_power", fresnelPower);
            shaderMat.SetShaderParameter("u_scanline_speed", scanlineSpeed);
            shaderMat.SetShaderParameter("u_pulse_speed", pulseSpeed);
            return shaderMat;
        }

        // Clean fallback translucent hologram material when ghost_preview.gdshader is not yet ready.
        return new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
            AlbedoColor = new Color(tint.R, tint.G, tint.B, Mathf.Clamp(alpha + 0.12f, 0.25f, 0.72f)),
            Roughness = 0.25f,
            EmissionEnabled = true,
            Emission = tint,
            EmissionEnergyMultiplier = 0.75f
        };
    }

    private Material GetGhostMaterial(StabilityPreviewState state)
    {
        return _ghostMaterials.TryGetValue(state, out var mat)
            ? mat
            : _ghostMaterials[StabilityPreviewState.Stable];
    }

    private void EnsureSingleGhostMesh(SandboxServices services, string pieceId)
    {
        if (string.Equals(_builtSinglePieceId, pieceId, StringComparison.OrdinalIgnoreCase) &&
            _singleGhostRoot.GetChildCount() > 0)
        {
            return;
        }

        ClearChildren(_singleGhostRoot);
        List<MeshPart> parts = GetOrLoadPieceMeshParts(services.Catalog.GetPiece(pieceId));
        AttachMeshParts(_singleGhostRoot, parts, Transform3D.Identity);
        _builtSinglePieceId = pieceId;
    }

    private void EnsurePropGhostMesh(SandboxServices services, string propId)
    {
        if (string.Equals(_builtPropId, propId, StringComparison.OrdinalIgnoreCase) &&
            _propGhostRoot.GetChildCount() > 0)
        {
            return;
        }

        ClearChildren(_propGhostRoot);
        List<MeshPart> parts = GetOrLoadPropMeshParts(services.Catalog.GetProp(propId));
        AttachMeshParts(_propGhostRoot, parts, Transform3D.Identity);
        _builtPropId = propId;
    }

    private void EnsureBlueprintGhostMeshes(SandboxServices services, BlueprintDocument doc, int rotY)
    {
        if (ReferenceEquals(_builtBlueprintRef, doc) && _builtBlueprintRotY == rotY && _blueprintGhostRoot.GetChildCount() > 0)
            return;

        ClearChildren(_blueprintGhostRoot);

        foreach (var entry in doc.Pieces)
        {
            GridPos local = new(
                entry.Pos.Length > 0 ? entry.Pos[0] : 0,
                entry.Pos.Length > 1 ? entry.Pos[1] : 0,
                entry.Pos.Length > 2 ? entry.Pos[2] : 0
            );
            GridPos rotatedCell = BlueprintIO.RotateGridOffset(local, rotY);
            int finalRotY = NormalizeRotY(entry.RotY + rotY);

            Transform3D pieceXform = new(
                Basis.FromEuler(new Vector3(0f, RotYToRadians(finalRotY), 0f)),
                ToGodot(rotatedCell.ToWorldBase(GridSizeMeters))
            );

            List<MeshPart> parts = GetOrLoadPieceMeshParts(services.Catalog.GetPiece(entry.Piece));
            AttachMeshParts(_blueprintGhostRoot, parts, pieceXform);
        }

        float propRotDelta = RotYToDegrees(rotY);
        foreach (var prop in doc.Props)
        {
            Vector3 localPos = new(
                prop.Pos.Length > 0 ? prop.Pos[0] : 0f,
                prop.Pos.Length > 1 ? prop.Pos[1] : 0f,
                prop.Pos.Length > 2 ? prop.Pos[2] : 0f
            );
            Vector3 rotatedPos = RotateVectorXZ(localPos, rotY);
            float rad = Mathf.DegToRad(prop.RotDeg + propRotDelta);

            Transform3D propXform = new(Basis.FromEuler(new Vector3(0f, rad, 0f)), rotatedPos);
            List<MeshPart> parts = GetOrLoadPropMeshParts(services.Catalog.GetProp(prop.Prop));
            AttachMeshParts(_blueprintGhostRoot, parts, propXform);
        }

        _builtBlueprintRef = doc;
        _builtBlueprintRotY = rotY;
    }

    private static void AttachMeshParts(Node3D parent, List<MeshPart> parts, Transform3D rootTransform)
    {
        foreach (var part in parts)
        {
            var mi = new MeshInstance3D
            {
                Mesh = part.Mesh,
                Transform = rootTransform * part.LocalTransform,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            parent.AddChild(mi);
        }
    }

    private static void ApplyGhostMaterialRecursive(Node root, Material mat)
    {
        foreach (Node child in root.GetChildren())
        {
            if (child is MeshInstance3D mi)
                mi.MaterialOverride = mat;
        }
    }

    private List<MeshPart> GetOrLoadPieceMeshParts(PieceSpec spec)
    {
        if (_pieceMeshCache.TryGetValue(spec.Id, out var cached))
            return cached;

        List<MeshPart>? loaded = TryExtractPartsFromScene(spec.IntactMeshPath);
        if (loaded == null || loaded.Count == 0)
            loaded = [new MeshPart(BuildFallbackPieceMesh(spec), Transform3D.Identity)];

        _pieceMeshCache[spec.Id] = loaded;
        return loaded;
    }

    private List<MeshPart> GetOrLoadPropMeshParts(PropSpec spec)
    {
        if (_propMeshCache.TryGetValue(spec.Id, out var cached))
            return cached;

        List<MeshPart>? loaded = TryExtractPartsFromScene(spec.MeshPath);
        if (loaded == null || loaded.Count == 0)
            loaded = [new MeshPart(BuildFallbackPropMesh(spec), Transform3D.Identity)];

        _propMeshCache[spec.Id] = loaded;
        return loaded;
    }

    private static List<MeshPart>? TryExtractPartsFromScene(string resourcePath)
    {
        if (string.IsNullOrWhiteSpace(resourcePath))
            return null;

        try
        {
            if (ResourceLoader.Exists(resourcePath))
            {
                Resource? res = ResourceLoader.Load(resourcePath);
                if (res is Mesh directMesh)
                    return [new MeshPart(directMesh, Transform3D.Identity)];

                if (res is PackedScene packed)
                {
                    Node? root = packed.Instantiate();
                    if (root != null)
                    {
                        var parts = new List<MeshPart>();
                        CollectMeshParts(root, Transform3D.Identity, parts);
                        root.Free();
                        if (parts.Count > 0)
                            return parts;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[LiveBuildController] PackedScene load failed for '{resourcePath}', trying runtime GLTF: {ex.Message}");
        }

        // Runtime GLB fallback when newly exported Blender .glb assets have not been imported yet.
        return TryLoadGlbRuntime(resourcePath);
    }

    private static List<MeshPart>? TryLoadGlbRuntime(string resourcePath)
    {
        if (!resourcePath.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) &&
            !resourcePath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string absPath = ProjectSettings.GlobalizePath(resourcePath);
        if (!File.Exists(absPath))
            return null;

        try
        {
            using var doc = new GltfDocument();
            using var state = new GltfState();
            if (doc.AppendFromFile(absPath, state) != Error.Ok)
                return null;

            Node? root = doc.GenerateScene(state);
            if (root == null)
                return null;

            var parts = new List<MeshPart>();
            CollectMeshParts(root, Transform3D.Identity, parts);
            root.Free();
            return parts.Count > 0 ? parts : null;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[LiveBuildController] Runtime GLTF fallback failed for '{resourcePath}': {ex.Message}");
            return null;
        }
    }

    private static void CollectMeshParts(Node node, Transform3D parentTransform, List<MeshPart> outParts)
    {
        Transform3D current = node is Node3D n3d ? parentTransform * n3d.Transform : parentTransform;
        if (node is MeshInstance3D mi && mi.Mesh != null)
            outParts.Add(new MeshPart(mi.Mesh, current));

        foreach (Node child in node.GetChildren())
            CollectMeshParts(child, current, outParts);
    }

    private void UpdateBuildGuides(GridPos cell, Vector3 worldBase, StabilityPreviewState state, string pieceId, int rotY)
    {
        if (_lastGuideVisible &&
            _lastGuideMode == SandboxMode.Build &&
            _lastGuideCell == cell &&
            _lastGuideRotY == rotY &&
            _lastGuideState == state &&
            string.Equals(_lastGuideId, pieceId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastGuideVisible = true;
        _lastGuideMode = SandboxMode.Build;
        _lastGuideCell = cell;
        _lastGuideRotY = rotY;
        _lastGuideState = state;
        _lastGuideId = pieceId;

        Color lineColor = GetGuideColor(state);
        Color subtleColor = new(lineColor.R, lineColor.G, lineColor.B, lineColor.A * 0.55f);

        _guideMesh.ClearSurfaces();
        _guideMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);

        // Ground cell footprint square at Y = GroundGuideY directly beneath cell.
        float half = GridSizeMeters * 0.5f;
        DrawGroundRect(worldBase.X - half, worldBase.X + half, worldBase.Z - half, worldBase.Z + half, GroundGuideY, subtleColor);
        DrawCornerBrackets(worldBase.X, worldBase.Z, half * 0.92f, 0.32f, GroundGuideY + 0.005f, lineColor);
        if (!pieceId.Equals("pillar", StringComparison.OrdinalIgnoreCase) &&
            !pieceId.Equals("floor_slab", StringComparison.OrdinalIgnoreCase))
        {
            DrawOrientationChevron(worldBase.X, worldBase.Z, half * 0.88f, rotY, GroundGuideY + 0.008f, lineColor);
        }

        // Crisp vertical elevation drop-line + ground footprint ring for elevated ghost pieces (Y > 0).
        if (cell.Y > 0 && worldBase.Y > 0.05f)
        {
            DrawElevationDropLine(worldBase.X, worldBase.Z, GroundGuideY, worldBase.Y, lineColor);
            DrawGroundCircle(worldBase.X, worldBase.Z, radius: 0.72f, segments: 28, GroundGuideY + 0.01f, lineColor);
            DrawGroundCrosshair(worldBase.X, worldBase.Z, halfLen: 0.24f, GroundGuideY + 0.01f, lineColor);
        }

        _guideMesh.SurfaceEnd();
        _guideMeshInstance.Visible = true;
    }

    private void DrawOrientationChevron(float cx, float cz, float offset, int rotY, float y, Color color)
    {
        Vector3 tip = new Vector3(cx, y, cz) + RotateVectorXZ(new Vector3(0f, 0f, offset + 0.22f), rotY);
        Vector3 leftWing = new Vector3(cx, y, cz) + RotateVectorXZ(new Vector3(-0.22f, 0f, offset - 0.04f), rotY);
        Vector3 rightWing = new Vector3(cx, y, cz) + RotateVectorXZ(new Vector3(0.22f, 0f, offset - 0.04f), rotY);
        AddLine(leftWing, tip, color);
        AddLine(rightWing, tip, color);
    }

    private void UpdateBlueprintGuides(
        BlueprintDocument doc,
        GridPos originCell,
        Vector3 worldOrigin,
        int rotY,
        StabilityPreviewState state)
    {
        if (_lastGuideVisible &&
            _lastGuideMode == SandboxMode.PrebuiltStamp &&
            _lastGuideCell == originCell &&
            _lastGuideRotY == rotY &&
            _lastGuideState == state &&
            string.Equals(_lastGuideId, doc.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastGuideVisible = true;
        _lastGuideMode = SandboxMode.PrebuiltStamp;
        _lastGuideCell = originCell;
        _lastGuideRotY = rotY;
        _lastGuideState = state;
        _lastGuideId = doc.Name;

        int minX = int.MaxValue, maxX = int.MinValue;
        int minZ = int.MaxValue, maxZ = int.MinValue;
        foreach (var entry in doc.Pieces)
        {
            GridPos local = new(
                entry.Pos.Length > 0 ? entry.Pos[0] : 0,
                entry.Pos.Length > 1 ? entry.Pos[1] : 0,
                entry.Pos.Length > 2 ? entry.Pos[2] : 0
            );
            GridPos wc = originCell + BlueprintIO.RotateGridOffset(local, rotY);
            if (wc.X < minX) minX = wc.X;
            if (wc.X > maxX) maxX = wc.X;
            if (wc.Z < minZ) minZ = wc.Z;
            if (wc.Z > maxZ) maxZ = wc.Z;
        }

        float half = GridSizeMeters * 0.5f;
        float x0 = minX * GridSizeMeters - half;
        float x1 = maxX * GridSizeMeters + half;
        float z0 = minZ * GridSizeMeters - half;
        float z1 = maxZ * GridSizeMeters + half;
        float cx = (x0 + x1) * 0.5f;
        float cz = (z0 + z1) * 0.5f;

        Color lineColor = GetGuideColor(state);
        Color subtleColor = new(lineColor.R, lineColor.G, lineColor.B, lineColor.A * 0.6f);

        _guideMesh.ClearSurfaces();
        _guideMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);

        DrawGroundRect(x0, x1, z0, z1, GroundGuideY, lineColor);
        DrawGroundCrosshair(cx, cz, 0.65f, GroundGuideY + 0.01f, subtleColor);

        if (originCell.Y > 0 && worldOrigin.Y > 0.05f)
        {
            DrawElevationDropLine(cx, cz, GroundGuideY, worldOrigin.Y, lineColor);
            DrawElevationDropLine(x0, z0, GroundGuideY, worldOrigin.Y, subtleColor);
            DrawElevationDropLine(x1, z0, GroundGuideY, worldOrigin.Y, subtleColor);
            DrawElevationDropLine(x1, z1, GroundGuideY, worldOrigin.Y, subtleColor);
            DrawElevationDropLine(x0, z1, GroundGuideY, worldOrigin.Y, subtleColor);
            DrawGroundCircle(cx, cz, MathF.Min(1.2f, MathF.Min(x1 - x0, z1 - z0) * 0.35f), 28, GroundGuideY + 0.01f, lineColor);
        }

        _guideMesh.SurfaceEnd();
        _guideMeshInstance.Visible = true;
    }

    private void UpdatePropGuides(Vector3 worldPos, PropSpec spec, int rotY)
    {
        if (_lastGuideVisible &&
            _lastGuideMode == SandboxMode.PropPlace &&
            _lastGuidePropPos.DistanceSquaredTo(worldPos) < 1e-4f &&
            _lastGuideRotY == rotY &&
            string.Equals(_lastGuideId, spec.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastGuideVisible = true;
        _lastGuideMode = SandboxMode.PropPlace;
        _lastGuidePropPos = worldPos;
        _lastGuideRotY = rotY;
        _lastGuideState = StabilityPreviewState.Stable;
        _lastGuideId = spec.Id;

        Color lineColor = GetGuideColor(StabilityPreviewState.Stable);
        float ringRadius = MathF.Max(0.45f, spec.Radius * 1.25f);

        _guideMesh.ClearSurfaces();
        _guideMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);

        DrawGroundCircle(worldPos.X, worldPos.Z, ringRadius, 28, GroundGuideY + 0.01f, lineColor);
        DrawGroundCrosshair(worldPos.X, worldPos.Z, ringRadius * 0.45f, GroundGuideY + 0.01f, lineColor);

        if (worldPos.Y > 0.08f)
        {
            DrawElevationDropLine(worldPos.X, worldPos.Z, GroundGuideY, worldPos.Y, lineColor);
            DrawGroundCircle(worldPos.X, worldPos.Z, ringRadius * 0.85f, 24, worldPos.Y + 0.01f, lineColor);
        }

        _guideMesh.SurfaceEnd();
        _guideMeshInstance.Visible = true;
    }

    private void DrawElevationDropLine(float x, float z, float yStart, float yEnd, Color color)
    {
        AddLine(new Vector3(x, yStart, z), new Vector3(x, yEnd, z), color);

        // Subtle horizontal floor-elevation ticks every 2m along the drop-line for instant height reading.
        Color tickColor = new(color.R, color.G, color.B, color.A * 0.7f);
        float tickHalf = 0.16f;
        for (float y = GridSizeMeters; y < yEnd - 0.1f; y += GridSizeMeters)
        {
            AddLine(new Vector3(x - tickHalf, y, z), new Vector3(x + tickHalf, y, z), tickColor);
            AddLine(new Vector3(x, y, z - tickHalf), new Vector3(x, y, z + tickHalf), tickColor);
        }
    }

    private void DrawGroundRect(float x0, float x1, float z0, float z1, float y, Color color)
    {
        Vector3 a = new(x0, y, z0);
        Vector3 b = new(x1, y, z0);
        Vector3 c = new(x1, y, z1);
        Vector3 d = new(x0, y, z1);
        AddLine(a, b, color);
        AddLine(b, c, color);
        AddLine(c, d, color);
        AddLine(d, a, color);
    }

    private void DrawCornerBrackets(float cx, float cz, float halfSize, float legLen, float y, Color color)
    {
        float minX = cx - halfSize;
        float maxX = cx + halfSize;
        float minZ = cz - halfSize;
        float maxZ = cz + halfSize;

        AddLine(new Vector3(minX, y, minZ), new Vector3(minX + legLen, y, minZ), color);
        AddLine(new Vector3(minX, y, minZ), new Vector3(minX, y, minZ + legLen), color);

        AddLine(new Vector3(maxX, y, minZ), new Vector3(maxX - legLen, y, minZ), color);
        AddLine(new Vector3(maxX, y, minZ), new Vector3(maxX, y, minZ + legLen), color);

        AddLine(new Vector3(maxX, y, maxZ), new Vector3(maxX - legLen, y, maxZ), color);
        AddLine(new Vector3(maxX, y, maxZ), new Vector3(maxX, y, maxZ - legLen), color);

        AddLine(new Vector3(minX, y, maxZ), new Vector3(minX + legLen, y, maxZ), color);
        AddLine(new Vector3(minX, y, maxZ), new Vector3(minX, y, maxZ - legLen), color);
    }

    private void DrawGroundCircle(float cx, float cz, float radius, int segments, float y, Color color)
    {
        float step = Mathf.Tau / segments;
        for (int i = 0; i < segments; i++)
        {
            float a0 = i * step;
            float a1 = (i + 1) * step;
            AddLine(
                new Vector3(cx + MathF.Cos(a0) * radius, y, cz + MathF.Sin(a0) * radius),
                new Vector3(cx + MathF.Cos(a1) * radius, y, cz + MathF.Sin(a1) * radius),
                color
            );
        }
    }

    private void DrawGroundCrosshair(float cx, float cz, float halfLen, float y, Color color)
    {
        AddLine(new Vector3(cx - halfLen, y, cz), new Vector3(cx + halfLen, y, cz), color);
        AddLine(new Vector3(cx, y, cz - halfLen), new Vector3(cx, y, cz + halfLen), color);
    }

    private void AddLine(Vector3 a, Vector3 b, Color color)
    {
        _guideMesh.SurfaceSetColor(color);
        _guideMesh.SurfaceAddVertex(a);
        _guideMesh.SurfaceSetColor(color);
        _guideMesh.SurfaceAddVertex(b);
    }

    private static Color GetGuideColor(StabilityPreviewState state) => state switch
    {
        StabilityPreviewState.Stable => new Color(0.15f, 0.88f, 0.98f, 0.92f),
        StabilityPreviewState.NearLimit => new Color(0.99f, 0.70f, 0.14f, 0.95f),
        StabilityPreviewState.WillCollapse => new Color(0.98f, 0.22f, 0.20f, 0.96f),
        StabilityPreviewState.Blocked => new Color(0.80f, 0.16f, 0.20f, 0.80f),
        _ => new Color(0.15f, 0.88f, 0.98f, 0.92f)
    };

    private static Mesh BuildFallbackPieceMesh(PieceSpec spec)
    {
        float sx = spec.SizeMeters.Length > 0 ? spec.SizeMeters[0] : 2.0f;
        float sy = spec.SizeMeters.Length > 1 ? spec.SizeMeters[1] : 2.0f;
        float sz = spec.SizeMeters.Length > 2 ? spec.SizeMeters[2] : 0.28f;

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        switch (spec.Id.ToLowerInvariant())
        {
            case "wall":
                AppendBox(st, new Vector3(0f, 0.08f, 0f), new Vector3(sx, 0.16f, sz + 0.04f));
                AppendBox(st, new Vector3(0f, sy * 0.5f, 0f), new Vector3(sx, sy, sz));
                AppendBox(st, new Vector3(0f, sy - 0.05f, 0f), new Vector3(sx, 0.10f, sz + 0.03f));
                break;

            case "window_wall":
                // Slender architectural wall with slim mullions, projecting sill/lintel, and recessed glass.
                AppendBox(st, new Vector3(0f, 0.34f, 0f), new Vector3(sx, 0.68f, sz));
                AppendBox(st, new Vector3(0f, sy - 0.20f, 0f), new Vector3(sx, 0.40f, sz));
                AppendBox(st, new Vector3(-sx * 0.38f, sy * 0.57f, 0f), new Vector3(sx * 0.24f, sy - 1.08f, sz));
                AppendBox(st, new Vector3(sx * 0.38f, sy * 0.57f, 0f), new Vector3(sx * 0.24f, sy - 1.08f, sz));
                AppendBox(st, new Vector3(0f, 0.69f, 0f), new Vector3(sx * 0.60f, 0.06f, sz + 0.08f));
                AppendBox(st, new Vector3(0f, sy - 0.39f, 0f), new Vector3(sx * 0.60f, 0.06f, sz + 0.08f));
                AppendBox(st, new Vector3(0f, sy * 0.57f, 0f), new Vector3(0.045f, sy - 1.08f, 0.07f));
                AppendBox(st, new Vector3(0f, sy * 0.57f, 0f), new Vector3(sx * 0.52f, 0.045f, 0.07f));
                AppendBox(st, new Vector3(0f, sy * 0.57f, 0f), new Vector3(sx * 0.52f, sy - 1.08f, 0.03f));
                break;

            case "curtain_wall":
                // Manhattan floor-to-ceiling skyscraper glazing: slim spandrel + razor-thin aluminum mullions + glass.
                AppendBox(st, new Vector3(0f, 0.13f, 0f), new Vector3(sx, 0.26f, sz));
                AppendBox(st, new Vector3(0f, sy - 0.04f, 0f), new Vector3(sx, 0.08f, sz * 0.72f));
                AppendBox(st, new Vector3(-sx * 0.485f, sy * 0.5f, 0f), new Vector3(0.055f, sy, sz * 0.78f));
                AppendBox(st, new Vector3(sx * 0.485f, sy * 0.5f, 0f), new Vector3(0.055f, sy, sz * 0.78f));
                AppendBox(st, new Vector3(0f, sy * 0.5f, 0f), new Vector3(0.045f, sy, sz * 0.72f));
                AppendBox(st, new Vector3(0f, sy * 0.58f, 0f), new Vector3(sx, 0.045f, sz * 0.70f));
                AppendBox(st, new Vector3(0f, sy * 0.56f, 0f), new Vector3(sx - 0.06f, sy - 0.30f, 0.03f));
                break;

            case "door_wall":
                // Recessed architectural doorway with awning lintel, glazed transom, threshold step, and door leaf.
                AppendBox(st, new Vector3(-sx * 0.37f, sy * 0.5f, 0f), new Vector3(sx * 0.26f, sy, sz));
                AppendBox(st, new Vector3(sx * 0.37f, sy * 0.5f, 0f), new Vector3(sx * 0.26f, sy, sz));
                AppendBox(st, new Vector3(0f, sy - 0.14f, 0f), new Vector3(sx, 0.28f, sz));
                AppendBox(st, new Vector3(0f, sy - 0.34f, sz * 0.65f), new Vector3(sx * 0.66f, 0.07f, sz * 1.45f));
                AppendBox(st, new Vector3(0f, 0.03f, sz * 0.22f), new Vector3(sx * 0.56f, 0.06f, sz * 1.30f));
                AppendBox(st, new Vector3(0f, 0.76f, -sz * 0.14f), new Vector3(sx * 0.46f, 1.40f, 0.07f));
                AppendBox(st, new Vector3(0f, 1.60f, -sz * 0.06f), new Vector3(sx * 0.46f, 0.24f, 0.03f));
                break;

            case "pillar":
                AppendBox(st, new Vector3(0f, 0.09f, 0f), new Vector3(sx * 1.28f, 0.18f, sz * 1.28f));
                AppendBox(st, new Vector3(0f, sy * 0.5f, 0f), new Vector3(sx, sy, sz));
                AppendBox(st, new Vector3(0f, sy - 0.08f, 0f), new Vector3(sx * 1.28f, 0.16f, sz * 1.28f));
                break;

            case "floor_slab":
                AppendBox(st, new Vector3(0f, sy * 0.5f, 0f), new Vector3(sx, sy, sz));
                AppendBox(st, new Vector3(0f, sy - 0.04f, 0f), new Vector3(sx + 0.04f, 0.08f, sz + 0.04f));
                break;

            case "road_deck":
                // Asphalt highway deck with concrete sidewalk curbs and steel crash guardrails on +/-Z edges.
                AppendBox(st, new Vector3(0f, 0.12f, 0f), new Vector3(sx, 0.24f, sz));
                AppendBox(st, new Vector3(0f, 0.29f, -sz * 0.43f), new Vector3(sx, 0.12f, 0.26f));
                AppendBox(st, new Vector3(0f, 0.29f, sz * 0.43f), new Vector3(sx, 0.12f, 0.26f));
                // Guardrail rails & posts along both highway edges
                for (int side = -1; side <= 1; side += 2)
                {
                    float railZ = side * (sz * 0.47f);
                    AppendBox(st, new Vector3(0f, 0.78f, railZ), new Vector3(sx, 0.07f, 0.06f));
                    AppendBox(st, new Vector3(0f, 0.56f, railZ), new Vector3(sx, 0.10f, 0.05f));
                    AppendBox(st, new Vector3(-sx * 0.40f, 0.56f, railZ), new Vector3(0.06f, 0.50f, 0.06f));
                    AppendBox(st, new Vector3(0f, 0.56f, railZ), new Vector3(0.06f, 0.50f, 0.06f));
                    AppendBox(st, new Vector3(sx * 0.40f, 0.56f, railZ), new Vector3(0.06f, 0.50f, 0.06f));
                }
                break;

            case "beam":
                // Slender bolted steel I-beam girder with web stiffeners & end plates.
                AppendBox(st, new Vector3(0f, 0.04f, 0f), new Vector3(sx, 0.08f, sz));
                AppendBox(st, new Vector3(0f, sy * 0.5f, 0f), new Vector3(sx, sy - 0.14f, sz * 0.26f));
                AppendBox(st, new Vector3(0f, sy - 0.04f, 0f), new Vector3(sx, 0.08f, sz));
                AppendBox(st, new Vector3(-sx * 0.485f, sy * 0.5f, 0f), new Vector3(0.03f, sy, sz * 0.96f));
                AppendBox(st, new Vector3(sx * 0.485f, sy * 0.5f, 0f), new Vector3(0.03f, sy, sz * 0.96f));
                break;

            case "sloped_roof":
                // Thin-profile overhanging pitched architectural roof shell (~32° pitch, zero blocky wedge).
                AppendPitchedRoofShell(st, sx, sy, sz, thickness: 0.16f);
                break;

            case "stairs":
                // 8-step open-stringer architectural staircase with side stringers and slim handrails.
                const int steps = 8;
                float stepH = sy / steps;
                float stepD = sz / steps;
                for (int i = 0; i < steps; i++)
                {
                    float yTop = (i + 1) * stepH;
                    float zCenter = -sz * 0.5f + (i + 0.5f) * stepD;
                    AppendBox(st, new Vector3(0f, yTop - 0.045f, zCenter), new Vector3(sx - 0.16f, 0.09f, stepD + 0.04f));
                }
                for (int side = -1; side <= 1; side += 2)
                {
                    float xEdge = side * (sx * 0.46f);
                    AppendStrut(st, new Vector3(xEdge, 0.08f, -sz * 0.46f), new Vector3(xEdge, sy - 0.08f, sz * 0.46f), 0.12f, 0.08f);
                    AppendStrut(st, new Vector3(xEdge, 0.92f, -sz * 0.46f), new Vector3(xEdge, sy + 0.82f, sz * 0.46f), 0.045f, 0.045f);
                    AppendBox(st, new Vector3(xEdge, 0.48f, -sz * 0.46f), new Vector3(0.04f, 0.90f, 0.04f));
                    AppendBox(st, new Vector3(xEdge, sy + 0.36f, sz * 0.46f), new Vector3(0.04f, 0.90f, 0.04f));
                }
                break;

            case "support_brace":
                // Slender flanged diagonal structural brace with gusseted chords.
                AppendBox(st, new Vector3(0f, sy - 0.10f, 0f), new Vector3(sx, 0.20f, sz));
                AppendBox(st, new Vector3(-sx * 0.44f, sy * 0.5f, 0f), new Vector3(0.18f, sy, sz * 0.92f));
                AppendStrut(st, new Vector3(-sx * 0.42f, 0.16f, 0f), new Vector3(sx * 0.44f, sy - 0.14f, 0f), 0.16f, sz * 0.78f);
                break;

            case "truss_span":
                // Multi-member steel Warren lattice bridge truss with chords, end posts, and X-laced web struts.
                AppendBox(st, new Vector3(0f, 0.10f, 0f), new Vector3(sx, 0.20f, sz));
                AppendBox(st, new Vector3(0f, sy - 0.10f, 0f), new Vector3(sx, 0.20f, sz));
                AppendBox(st, new Vector3(-sx * 0.46f, sy * 0.5f, 0f), new Vector3(0.16f, sy, sz * 0.92f));
                AppendBox(st, new Vector3(sx * 0.46f, sy * 0.5f, 0f), new Vector3(0.16f, sy, sz * 0.92f));
                AppendStrut(st, new Vector3(-sx * 0.44f, 0.16f, 0f), new Vector3(0f, sy - 0.16f, 0f), 0.11f, sz * 0.64f);
                AppendStrut(st, new Vector3(0f, sy - 0.16f, 0f), new Vector3(sx * 0.44f, 0.16f, 0f), 0.11f, sz * 0.64f);
                AppendStrut(st, new Vector3(-sx * 0.44f, sy - 0.16f, 0f), new Vector3(0f, 0.16f, 0f), 0.09f, sz * 0.56f);
                AppendStrut(st, new Vector3(0f, 0.16f, 0f), new Vector3(sx * 0.44f, sy - 0.16f, 0f), 0.09f, sz * 0.56f);
                break;

            case "rooftop_hvac":
                // Twin chiller cabinets, circular top fan cowls, galvanized duct elbow, vent stack, and antenna mast.
                AppendBox(st, new Vector3(0f, 0.05f, 0f), new Vector3(sx * 0.96f, 0.10f, sz * 0.96f));
                AppendBox(st, new Vector3(-0.34f, 0.50f, -0.18f), new Vector3(0.86f, 0.80f, 1.10f));
                AppendBox(st, new Vector3(0.46f, 0.42f, 0.24f), new Vector3(0.64f, 0.64f, 0.82f));
                AppendBox(st, new Vector3(-0.34f, 0.96f, -0.40f), new Vector3(0.46f, 0.14f, 0.46f));
                AppendBox(st, new Vector3(-0.34f, 0.96f, 0.08f), new Vector3(0.46f, 0.14f, 0.46f));
                AppendBox(st, new Vector3(0.14f, 0.62f, -0.52f), new Vector3(0.56f, 0.24f, 0.24f));
                AppendBox(st, new Vector3(0.56f, 0.68f, -0.52f), new Vector3(0.14f, 0.92f, 0.14f));
                AppendBox(st, new Vector3(0.70f, sy * 0.72f, 0.66f), new Vector3(0.04f, sy * 1.15f, 0.04f));
                break;

            default:
                AppendBox(st, new Vector3(0f, sy * 0.5f, 0f), new Vector3(sx, sy, sz));
                break;
        }

        st.GenerateNormals();
        return st.Commit();
    }

    private static Mesh BuildFallbackPropMesh(PropSpec spec)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        if (spec.Id.Equals("drop_weight", StringComparison.OrdinalIgnoreCase))
        {
            float w = spec.Radius * 2.0f;
            AppendBox(st, new Vector3(0f, spec.Height * 0.5f, 0f), new Vector3(w, spec.Height, w));
            AppendBox(st, new Vector3(0f, spec.Height + 0.14f, 0f), new Vector3(w * 0.34f, 0.28f, w * 0.16f));
        }
        else
        {
            AppendCylinder(st, spec.Radius, spec.Height, segments: 18);
        }

        st.GenerateNormals();
        return st.Commit();
    }

    private static void AppendBox(SurfaceTool st, Vector3 center, Vector3 size)
    {
        Vector3 h = size * 0.5f;
        Vector3 p000 = center + new Vector3(-h.X, -h.Y, -h.Z);
        Vector3 p100 = center + new Vector3(h.X, -h.Y, -h.Z);
        Vector3 p110 = center + new Vector3(h.X, h.Y, -h.Z);
        Vector3 p010 = center + new Vector3(-h.X, h.Y, -h.Z);
        Vector3 p001 = center + new Vector3(-h.X, -h.Y, h.Z);
        Vector3 p101 = center + new Vector3(h.X, -h.Y, h.Z);
        Vector3 p111 = center + new Vector3(h.X, h.Y, h.Z);
        Vector3 p011 = center + new Vector3(-h.X, h.Y, h.Z);

        // +Z front
        AppendQuad(st, p001, p101, p111, p011);
        // -Z back
        AppendQuad(st, p100, p000, p010, p110);
        // +X right
        AppendQuad(st, p101, p100, p110, p111);
        // -X left
        AppendQuad(st, p000, p001, p011, p010);
        // +Y top
        AppendQuad(st, p011, p111, p110, p010);
        // -Y bottom
        AppendQuad(st, p000, p100, p101, p001);
    }

    private static void AppendPitchedRoofShell(SurfaceTool st, float sx, float sy, float sz, float thickness)
    {
        float hx = sx * 0.5f;
        float zFront = sz * 0.5f;
        float zRear = -MathF.Min(1.0f, sz * 0.465f);
        float yTopRear = MathF.Max(thickness + 0.25f, sy);
        float yBotRear = yTopRear - thickness;

        // 8 vertices of the thin sloped roof slab rising from front eave (+Z, Y=0) to rear ridge (-Z, Y=sy).
        Vector3 fB0 = new(-hx, 0f, zFront);
        Vector3 fB1 = new(hx, 0f, zFront);
        Vector3 fT0 = new(-hx, thickness, zFront);
        Vector3 fT1 = new(hx, thickness, zFront);

        Vector3 rB0 = new(-hx, yBotRear, zRear);
        Vector3 rB1 = new(hx, yBotRear, zRear);
        Vector3 rT0 = new(-hx, yTopRear, zRear);
        Vector3 rT1 = new(hx, yTopRear, zRear);

        // Upper sloped roof surface
        AppendQuad(st, fT0, fT1, rT1, rT0);
        // Lower soffit surface
        AppendQuad(st, rB0, rB1, fB1, fB0);
        // Front eave fascia (+Z)
        AppendQuad(st, fB0, fB1, fT1, fT0);
        // Rear ridge face (-Z)
        AppendQuad(st, rB1, rB0, rT0, rT1);
        // Left gable edge (-X)
        AppendQuad(st, rB0, fB0, fT0, rT0);
        // Right gable edge (+X)
        AppendQuad(st, fB1, rB1, rT1, fT1);

        // Crisp ridge cap along top rear seam
        AppendBox(st, new Vector3(0f, yTopRear + 0.025f, zRear + 0.04f), new Vector3(sx, 0.06f, 0.14f));
    }

    private static void AppendStrut(SurfaceTool st, Vector3 start, Vector3 end, float width, float depth)
    {
        Vector3 dir = end - start;
        float len = dir.Length();
        if (len < 1e-4f) return;

        Vector3 fwd = dir / len;
        Vector3 refUp = MathF.Abs(fwd.Y) > 0.92f ? Vector3.Right : Vector3.Up;
        Vector3 side = fwd.Cross(refUp).Normalized();
        Vector3 up = side.Cross(fwd).Normalized();

        Vector3 hw = up * (width * 0.5f);
        Vector3 hd = side * (depth * 0.5f);

        Vector3 a0 = start - hw - hd;
        Vector3 a1 = start + hw - hd;
        Vector3 a2 = start + hw + hd;
        Vector3 a3 = start - hw + hd;

        Vector3 b0 = end - hw - hd;
        Vector3 b1 = end + hw - hd;
        Vector3 b2 = end + hw + hd;
        Vector3 b3 = end - hw + hd;

        AppendQuad(st, a0, a1, b1, b0);
        AppendQuad(st, a1, a2, b2, b1);
        AppendQuad(st, a2, a3, b3, b2);
        AppendQuad(st, a3, a0, b0, b3);
        AppendQuad(st, a3, a2, a1, a0);
        AppendQuad(st, b0, b1, b2, b3);
    }

    private static void AppendCylinder(SurfaceTool st, float radius, float height, int segments)
    {
        float step = Mathf.Tau / segments;
        Vector3 bottomCenter = Vector3.Zero;
        Vector3 topCenter = new(0f, height, 0f);

        for (int i = 0; i < segments; i++)
        {
            float a0 = i * step;
            float a1 = (i + 1) * step;
            Vector3 b0 = new(MathF.Cos(a0) * radius, 0f, MathF.Sin(a0) * radius);
            Vector3 b1 = new(MathF.Cos(a1) * radius, 0f, MathF.Sin(a1) * radius);
            Vector3 t0 = new(b0.X, height, b0.Z);
            Vector3 t1 = new(b1.X, height, b1.Z);

            AppendQuad(st, b1, b0, t0, t1);
            AppendTri(st, topCenter, t1, t0);
            AppendTri(st, bottomCenter, b0, b1);
        }
    }

    private static void AppendQuad(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        AppendTri(st, a, b, c);
        AppendTri(st, a, c, d);
    }

    private static void AppendTri(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c)
    {
        st.AddVertex(a);
        st.AddVertex(b);
        st.AddVertex(c);
    }

    private void OnModeChanged(SandboxMode mode)
    {
        InvalidateGuideCache();
        if (mode == SandboxMode.Tool)
            HideAllGhosts();
    }

    private void OnCatalogChanged()
    {
        RefreshMaterials();
    }

    private void HideAllGhosts()
    {
        _hasValidTarget = false;
        if (_singleGhostRoot != null) _singleGhostRoot.Visible = false;
        if (_blueprintGhostRoot != null) _blueprintGhostRoot.Visible = false;
        if (_propGhostRoot != null) _propGhostRoot.Visible = false;
        SetGuideVisible(false);
    }

    private void SetGuideVisible(bool visible)
    {
        if (_guideMeshInstance != null)
            _guideMeshInstance.Visible = visible;
        if (!visible)
            _lastGuideVisible = false;
    }

    private void InvalidateGuideCache()
    {
        _lastGuideVisible = false;
        _lastGuideMode = (SandboxMode)(-1);
    }

    private static void ClearChildren(Node parent)
    {
        foreach (Node child in parent.GetChildren())
        {
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }

    private static bool IsCellWithinBaseplate(SandboxServices services, GridPos cell)
    {
        if (cell.Y < 0 || cell.Y > IsoCameraRig.MaxSliceLayer + 4)
            return false;

        float halfPlate = (services.Catalog?.Atmosphere.BaseplateSizeMeters ?? 64) * 0.5f;
        float wx = MathF.Abs(cell.X * GridSizeMeters);
        float wz = MathF.Abs(cell.Z * GridSizeMeters);
        return wx <= halfPlate - 0.5f && wz <= halfPlate - 0.5f;
    }

    private static bool IsWorldPosWithinBaseplate(SandboxServices services, Vector3 worldPos, float marginMeters)
    {
        float halfPlate = (services.Catalog?.Atmosphere.BaseplateSizeMeters ?? 64) * 0.5f;
        return MathF.Abs(worldPos.X) <= halfPlate - marginMeters &&
               MathF.Abs(worldPos.Z) <= halfPlate - marginMeters &&
               worldPos.Y >= -0.1f;
    }

    private static GridPos DominantCardinal(Vector3 normal)
    {
        float ax = MathF.Abs(normal.X);
        float ay = MathF.Abs(normal.Y);
        float az = MathF.Abs(normal.Z);

        if (ay >= ax && ay >= az)
            return new GridPos(0, normal.Y >= 0f ? 1 : -1, 0);
        if (ax >= az)
            return new GridPos(normal.X >= 0f ? 1 : -1, 0, 0);
        return new GridPos(0, 0, normal.Z >= 0f ? 1 : -1);
    }

    private static Vector3 RotateVectorXZ(Vector3 local, int rotYSteps)
    {
        int r = NormalizeRotY(rotYSteps);
        return r switch
        {
            1 => new Vector3(-local.Z, local.Y, local.X),
            2 => new Vector3(-local.X, local.Y, -local.Z),
            3 => new Vector3(local.Z, local.Y, -local.X),
            _ => local
        };
    }

    private static int NormalizeRotY(int rotY) => ((rotY % 4) + 4) % 4;

    // Matches BlueprintIO.RotateGridOffset: rotY=1 rotates (X,Z) -> (-Z,X) which is -90° around Godot +Y.
    private static float RotYToRadians(int rotY) => -NormalizeRotY(rotY) * (Mathf.Pi * 0.5f);
    private static float RotYToDegrees(int rotY) => -NormalizeRotY(rotY) * 90.0f;

    private static Vector3 ToGodot(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);
    private static System.Numerics.Vector3 ToNumerics(Vector3 v) => new(v.X, v.Y, v.Z);

    private bool IsPointerInsideViewport()
    {
        Viewport? vp = GetViewport();
        if (vp == null) return false;
        return vp.GetVisibleRect().HasPoint(vp.GetMousePosition());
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
