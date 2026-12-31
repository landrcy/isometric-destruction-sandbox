using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// 3D Heavy Demolition Sledgehammer tool:
/// - Hover shows a forged steel + hickory wood 3D sledgehammer poised at your cursor target.
/// - Left-Click (or hold): fast crisp sledgehammer swing — punches brick/wood/glass/concrete cleanly
///   with directional knockback, sparks, and connected glass shatter cascades!
/// - Right-Click: Charged Heavy Overhead Smash (1.5× radius, 1.8× punch) that caves in reinforced masonry!
/// </summary>
public partial class SledgehammerTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Sledgehammer;

    private Node3D _hammerAnchor = null!;
    private Node3D _hammerPivot = null!;
    private CpuParticles3D _impactSparks = null!;
    private GizmoCanvas _gizmo = null!;

    private bool _isActive;
    private bool _holdingSwing;
    private bool _swingInProgress;
    private bool _swingIsHeavy;
    private bool _impactFired;
    private float _swingElapsed;
    private float _swingDuration;
    private Vector3 _swingHitPos;
    private Vector3 _swingDir = Vector3.Forward;

    private Vector3 _lastAimPos;
    private Vector3 _lastAimNormal = Vector3.Up;
    private bool _hasAim;

    private bool _scriptedOverride;

    public bool IsScriptedOverride => _scriptedOverride;

    public override void _Ready()
    {
        Name = "SledgehammerTool";
        _gizmo = new GizmoCanvas("SledgeTargetGizmo");
        AddChild(_gizmo.Instance);

        BuildHammerModel();
        BuildImpactSparks();
        _hammerAnchor.Visible = false;
    }

    private void BuildHammerModel()
    {
        _hammerAnchor = new Node3D { Name = "Sledgehammer3DAnchor" };
        AddChild(_hammerAnchor);

        // Pivot at the bottom of the handle so rotating X swings the heavy steel head in a crisp natural arc!
        _hammerPivot = new Node3D { Name = "SledgehammerSwingPivot" };
        _hammerAnchor.AddChild(_hammerPivot);

        var handleWoodMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.64f, 0.44f, 0.24f),
            Roughness = 0.72f,
            Metallic = 0.04f
        };
        var gripMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.14f, 0.14f, 0.16f),
            Roughness = 0.86f
        };
        var steelHeadMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.24f, 0.27f, 0.31f),
            Metallic = 0.82f,
            Roughness = 0.28f
        };
        var strikeFaceMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.70f, 0.74f, 0.78f),
            Metallic = 0.90f,
            Roughness = 0.18f
        };
        var collarMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.88f, 0.46f, 0.08f),
            Roughness = 0.42f,
            Metallic = 0.18f
        };

        // Scaled slightly larger than real-life (1.55m handle) so it reads crisply from the isometric camera!
        // Hickory wood handle along +Y from pivot
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "HickoryHandle",
            Mesh = new CylinderMesh { TopRadius = 0.055f, BottomRadius = 0.048f, Height = 1.50f, RadialSegments = 10 },
            MaterialOverride = handleWoodMat,
            Position = new Vector3(0f, 0.75f, 0f)
        });
        // Non-slip black rubber grip sleeve
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "RubberGrip",
            Mesh = new CylinderMesh { TopRadius = 0.058f, BottomRadius = 0.056f, Height = 0.46f, RadialSegments = 10 },
            MaterialOverride = gripMat,
            Position = new Vector3(0f, 0.24f, 0f)
        });
        // High-vis orange overstrike neck collar
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "OverstrikeCollar",
            Mesh = new CylinderMesh { TopRadius = 0.072f, BottomRadius = 0.064f, Height = 0.14f, RadialSegments = 10 },
            MaterialOverride = collarMat,
            Position = new Vector3(0f, 1.38f, 0f)
        });
        // Heavy forged cast-steel octagonal head (aligned along Z = striking axis!)
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "ForgedSteelHead",
            Mesh = new BoxMesh { Size = new Vector3(0.28f, 0.28f, 0.66f) },
            MaterialOverride = steelHeadMat,
            Position = new Vector3(0f, 1.52f, 0f)
        });
        // Polished chamfered hardened steel striking faces on front & back ends
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "FrontStrikeFace",
            Mesh = new BoxMesh { Size = new Vector3(0.24f, 0.24f, 0.08f) },
            MaterialOverride = strikeFaceMat,
            Position = new Vector3(0f, 1.52f, -0.35f)
        });
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "BackStrikeFace",
            Mesh = new BoxMesh { Size = new Vector3(0.24f, 0.24f, 0.08f) },
            MaterialOverride = strikeFaceMat,
            Position = new Vector3(0f, 1.52f, 0.35f)
        });
    }

    private void BuildImpactSparks()
    {
        var sparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.78f, 0.28f),
            EmissionEnergyMultiplier = 5.5f
        };
        var grad = new Gradient();
        grad.SetOffset(0, 0.0f);
        grad.SetColor(0, new Color(1.0f, 0.96f, 0.76f, 1.0f));
        grad.SetOffset(1, 1.0f);
        grad.SetColor(1, new Color(1.0f, 0.38f, 0.06f, 0.0f));

        _impactSparks = new CpuParticles3D
        {
            Name = "SledgeImpactSparks",
            Amount = 42,
            Lifetime = 0.45f,
            OneShot = true,
            Explosiveness = 0.95f,
            Emitting = false,
            LocalCoords = false,
            Mesh = new BoxMesh { Size = new Vector3(0.055f, 0.055f, 0.16f), Material = sparkMat },
            Direction = Vector3.Up,
            Spread = 78f,
            Gravity = new Vector3(0f, -14.0f, 0f),
            InitialVelocityMin = 4.5f,
            InitialVelocityMax = 11.5f,
            ColorRamp = grad
        };
        AddChild(_impactSparks);
    }

    public void OnActivated()
    {
        _isActive = true;
        _holdingSwing = false;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _holdingSwing = false;
        _scriptedOverride = false;
        _hammerAnchor.Visible = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _holdingSwing = false;
        _swingInProgress = false;
        _scriptedOverride = false;
        _hammerAnchor.Visible = false;
        _gizmo.Clear();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventMouseButton mb)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Left)
            {
                _holdingSwing = mb.Pressed;
                if (mb.Pressed && !_swingInProgress)
                {
                    if (TryStartSwingFromMouse(camera, mb.Position, isHeavy: false))
                        GetViewport().SetInputAsHandled();
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right && mb.Pressed && !_swingInProgress)
            {
                if (TryStartSwingFromMouse(camera, mb.Position, isHeavy: true))
                    GetViewport().SetInputAsHandled();
            }
        }
    }

    private bool TryStartSwingFromMouse(Camera3D camera, Vector2 mousePos, bool isHeavy)
    {
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out Vector3 hitNormal, out _))
            return false;

        Vector3 swingDir = (-hitNormal).LengthSquared() > 0.1f ? (-hitNormal).Normalized() : (hitPos - camera.GlobalPosition).Normalized();
        StartSwingAt(hitPos, swingDir, isHeavy);
        return true;
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        float simDt = MathF.Min(dt, 1.0f / 24.0f);

        if (!_isActive && !_scriptedOverride)
        {
            _hammerAnchor.Visible = false;
            return;
        }

        if (_swingInProgress)
        {
            StepSwing(simDt);
            return;
        }

        if (_scriptedOverride)
            return;

        bool suppressHover = SandboxServices.Instance?.SuppressToolHoverPreviews ?? false;
        if (pointerOverUi || suppressHover)
        {
            _hammerAnchor.Visible = false;
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out Vector3 aimNorm, out _))
        {
            _hasAim = false;
            _hammerAnchor.Visible = false;
            _gizmo.Clear();
            return;
        }

        _hasAim = true;
        _lastAimPos = aimPos;
        _lastAimNormal = aimNorm;

        Vector3 swingDir = (-aimNorm).LengthSquared() > 0.1f ? (-aimNorm).Normalized() : (aimPos - camera.GlobalPosition).Normalized();
        PoseHammerAt(aimPos, swingDir, swingAngleDeg: -14f);
        DrawTargetRing(aimPos, aimNorm, isHeavy: false);

        if (_holdingSwing)
            StartSwingAt(aimPos, swingDir, isHeavy: false);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    // =========================================================================
    // Public / Scripted Showcase API
    // =========================================================================

    public void SetScriptedHover(Vector3 targetPos, Vector3 swingDir, bool isHeavy = false)
    {
        _scriptedOverride = true;
        PoseHammerAt(targetPos, swingDir, swingAngleDeg: -18f);
        DrawTargetRing(targetPos, -swingDir, isHeavy);
    }

    public void ClearScriptedHover()
    {
        _scriptedOverride = false;
        if (!_swingInProgress)
            _hammerAnchor.Visible = false;
        _gizmo.Clear();
    }

    public void StartSwingAt(Vector3 hitPos, Vector3 swingDir, bool isHeavy = false)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        _swingInProgress = true;
        _swingIsHeavy = isHeavy;
        _impactFired = false;
        _swingElapsed = 0f;
        _swingDuration = isHeavy ? SledgeMath.HeavySwingDurationSec : SledgeMath.NormalSwingDurationSec;
        _swingHitPos = hitPos;
        _swingDir = swingDir.LengthSquared() > 1e-6f ? swingDir.Normalized() : Vector3.Forward;

        PoseHammerAt(_swingHitPos, _swingDir, SledgeMath.EvaluateSwingAngleDeg(0f));
        _hammerAnchor.Visible = true;
    }

    public void TickActiveSwings(float dt)
    {
        if (_swingInProgress && _scriptedOverride)
            StepSwing(MathF.Min(dt, 1.0f / 24.0f));
    }

    private void StepSwing(float dt)
    {
        _swingElapsed += dt;
        float u = Math.Clamp(_swingElapsed / _swingDuration, 0f, 1f);
        float angleDeg = SledgeMath.EvaluateSwingAngleDeg(u);
        PoseHammerAt(_swingHitPos, _swingDir, angleDeg);

        if (!_impactFired && u >= SledgeMath.ImpactNormalizedTime)
        {
            _impactFired = true;
            ExecuteImpact();
        }

        if (u >= 1.0f)
        {
            _swingInProgress = false;
            if (!_isActive && !_scriptedOverride)
                _hammerAnchor.Visible = false;
        }
    }

    private void ExecuteImpact()
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        VoxelMaterial hitMat = VoxelMaterial.Concrete;
        int broken = 0;
        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
        {
            broken = voxel.ApplySledgehammerStrike(_swingHitPos, _swingDir, _swingIsHeavy, out hitMat, out _);
        }

        // Also knock nearby dynamic props & detonate C4 on direct hammer hit!
        ToolController.Instance?.C4?.ApplyExternalForce(_swingHitPos, _swingIsHeavy ? 2.2f : 1.5f, forceStrength: _swingIsHeavy ? 280f : 160f);

        // Emit crisp metallic sparks at the hammer impact face
        _impactSparks.GlobalPosition = _swingHitPos - _swingDir * 0.08f;
        _impactSparks.Direction = (-_swingDir * 0.6f + Vector3.Up * 0.7f).Normalized();
        _impactSparks.Amount = _swingIsHeavy ? 54 : 30;
        _impactSparks.Restart();
        _impactSparks.Emitting = true;

        // Heavy physical punch camera kick & material-specific impact audio!
        SandboxServices.Instance?.Camera?.AddTrauma(_swingIsHeavy ? 0.34f : 0.19f);
        string matAudio = hitMat switch
        {
            VoxelMaterial.Glass or VoxelMaterial.CryoIce => "glass",
            VoxelMaterial.WoodPlank or VoxelMaterial.WoodBeam => "wood",
            VoxelMaterial.StructuralSteel or VoxelMaterial.RebarSteel or VoxelMaterial.SheetMetal => "steel",
            VoxelMaterial.Brick => "brick",
            _ => "concrete"
        };
        SandboxServices.Instance?.Audio?.PlayImpact(
            new ImpactAudioEvent(matAudio, new System.Numerics.Vector3(_swingHitPos.X, _swingHitPos.Y, _swingHitPos.Z), _swingIsHeavy ? 115f : 72f, broken > 0));
    }

    private void PoseHammerAt(Vector3 hitPos, Vector3 swingDir, float swingAngleDeg)
    {
        Vector3 fwd = new Vector3(swingDir.X, 0f, swingDir.Z);
        if (fwd.LengthSquared() < 1e-4f) fwd = Vector3.Forward;
        fwd = fwd.Normalized();
        Vector3 right = fwd.Cross(Vector3.Up).Normalized();
        Vector3 up = right.Cross(fwd).Normalized();

        // Position pivot back & below hitPos so the steel head meets hitPos cleanly at +26° impact angle!
        _hammerAnchor.GlobalPosition = hitPos - fwd * 1.18f + new Vector3(0f, -1.05f, 0f);
        // -Z of hammer head points along +fwd (toward target)
        _hammerAnchor.Basis = new Basis(right, up, -fwd);
        _hammerPivot.RotationDegrees = new Vector3(-swingAngleDeg, 0f, -10f);
        _hammerAnchor.Visible = true;
    }

    private void DrawTargetRing(Vector3 target, Vector3 normal, bool isHeavy)
    {
        _gizmo.Clear();
        float r = isHeavy ? SledgeMath.HeavyRadiusMeters : SledgeMath.NormalRadiusMeters;
        Color col = isHeavy ? new Color(1.0f, 0.56f, 0.14f, 0.92f) : new Color(0.86f, 0.88f, 0.92f, 0.82f);
        Vector3 n = normal.LengthSquared() > 0.01f ? normal.Normalized() : Vector3.Up;
        _gizmo.AddRing(target + n * 0.04f, n, r, 24, col, 0.045f);
        _gizmo.Commit();
    }
}
