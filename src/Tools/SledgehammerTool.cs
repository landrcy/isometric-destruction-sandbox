using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Studio-grade 3D Heavy Demolition Sledgehammer tool:
/// - Sculpted octagonal-beveled forged-steel demolition head (central forged eye boss, tapered cheek bevels,
///   twin polished hardened-steel striking faces, steel top wedge pin, brass/orange overstrike bolster collar,
///   contoured hickory hardwood shaft &amp; flared ribbed rubber grip).
/// - Natural angled overhead demolition swing arc with a glowing translucent kinetic swoosh trail + impact flash ring!
/// - Left-Click (or hold): crisp fast smash · Right-Click: Heavy Overhead Smash (1.5× radius, 1.8× punch).
/// </summary>
public partial class SledgehammerTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Sledgehammer;

    private Node3D _hammerAnchor = null!;
    private Node3D _hammerPivot = null!;
    private MeshInstance3D _swooshArc = null!;
    private StandardMaterial3D _swooshMat = null!;
    private MeshInstance3D _impactRing = null!;
    private StandardMaterial3D _impactRingMat = null!;
    private CpuParticles3D _impactSparks = null!;
    private GizmoCanvas _gizmo = null!;

    private bool _isActive;
    private bool _holdingSwing;
    private bool _swingInProgress;
    private bool _swingIsHeavy;
    private bool _impactFired;
    private float _swingElapsed;
    private float _swingDuration;
    private float _impactRingAge = 99f;
    private Vector3 _swingHitPos;
    private Vector3 _swingDir = Vector3.Forward;

    private bool _scriptedOverride;

    public bool IsScriptedOverride => _scriptedOverride;

    public override void _Ready()
    {
        Name = "SledgehammerTool";
        _gizmo = new GizmoCanvas("SledgeTargetGizmo");
        AddChild(_gizmo.Instance);

        BuildStudioSledgehammerModel();
        BuildImpactVfx();
        _hammerAnchor.Visible = false;
    }

    private void BuildStudioSledgehammerModel()
    {
        _hammerAnchor = new Node3D { Name = "Sledgehammer3DAnchor" };
        AddChild(_hammerAnchor);

        _hammerPivot = new Node3D { Name = "SledgehammerSwingPivot" };
        _hammerAnchor.AddChild(_hammerPivot);

        // Materials: warm oiled hickory hardwood, matte textured charcoal grip, forged gunmetal steel,
        // mirror-chamfered hardened strike faces, and machined bronze/vermilion overstrike guard collar.
        var hickoryMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.74f, 0.52f, 0.29f),
            Roughness = 0.58f,
            Metallic = 0.04f
        };
        var gripMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.11f, 0.12f, 0.14f),
            Roughness = 0.88f,
            Metallic = 0.06f
        };
        var gripBandMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.20f, 0.21f, 0.24f),
            Roughness = 0.78f
        };
        var collarMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.92f, 0.42f, 0.10f),
            Roughness = 0.36f,
            Metallic = 0.35f
        };
        var forgedBodyMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.21f, 0.23f, 0.27f),
            Metallic = 0.84f,
            Roughness = 0.32f
        };
        var chamferMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.36f, 0.39f, 0.44f),
            Metallic = 0.88f,
            Roughness = 0.24f
        };
        var strikeFaceMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.84f, 0.87f, 0.91f),
            Metallic = 0.94f,
            Roughness = 0.14f
        };

        // 1. Contoured Hickory Hardwood Shaft (bold readable scale for isometric camera: ~1.85m long)
        // Flared ergonomic butt pommel at grip end
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "PommelCap",
            Mesh = new CylinderMesh { TopRadius = 0.068f, BottomRadius = 0.088f, Height = 0.12f, RadialSegments = 12 },
            MaterialOverride = gripMat,
            Position = new Vector3(0f, 0.06f, 0f)
        });
        // Non-slip rubberized grip sleeve with 4 tactile grip ribs
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "GripSleeve",
            Mesh = new CylinderMesh { TopRadius = 0.066f, BottomRadius = 0.068f, Height = 0.56f, RadialSegments = 12 },
            MaterialOverride = gripMat,
            Position = new Vector3(0f, 0.40f, 0f)
        });
        for (int g = 0; g < 4; g++)
        {
            _hammerPivot.AddChild(new MeshInstance3D
            {
                Name = $"GripRib_{g}",
                Mesh = new CylinderMesh { TopRadius = 0.072f, BottomRadius = 0.072f, Height = 0.035f, RadialSegments = 12 },
                MaterialOverride = gripBandMat,
                Position = new Vector3(0f, 0.19f + g * 0.12f, 0f)
            });
        }
        // Tapered oiled hickory shaft thickening cleanly toward the head socket
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "HickoryShaftLower",
            Mesh = new CylinderMesh { TopRadius = 0.064f, BottomRadius = 0.056f, Height = 0.58f, RadialSegments = 12 },
            MaterialOverride = hickoryMat,
            Position = new Vector3(0f, 0.96f, 0f)
        });
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "HickoryShaftUpper",
            Mesh = new CylinderMesh { TopRadius = 0.078f, BottomRadius = 0.064f, Height = 0.40f, RadialSegments = 12 },
            MaterialOverride = hickoryMat,
            Position = new Vector3(0f, 1.44f, 0f)
        });
        // Heavy high-vis steel-reinforced overstrike neck bolster collar
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "OverstrikeCollar",
            Mesh = new CylinderMesh { TopRadius = 0.094f, BottomRadius = 0.082f, Height = 0.16f, RadialSegments = 12 },
            MaterialOverride = collarMat,
            Position = new Vector3(0f, 1.66f, 0f)
        });

        // 2. Sculpted Octagonal-Beveled Forged Demolition Head (aligned along Z = striking axis!)
        const float headY = 1.88f;
        // Central thick forged eye boss (8-sided octagonal cylinder rotated along Z!)
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "HeadCenterEyeBoss",
            Mesh = new CylinderMesh { TopRadius = 0.24f, BottomRadius = 0.24f, Height = 0.34f, RadialSegments = 8 },
            MaterialOverride = forgedBodyMat,
            Position = new Vector3(0f, headY, 0f),
            RotationDegrees = new Vector3(90f, 0f, 22.5f)
        });
        // Raised top & bottom eye socket lips + gleaming steel cross-wedge pin on top!
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "EyeSocketLip",
            Mesh = new BoxMesh { Size = new Vector3(0.24f, 0.46f, 0.28f) },
            MaterialOverride = forgedBodyMat,
            Position = new Vector3(0f, headY, 0f)
        });
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "TopWedgePin",
            Mesh = new BoxMesh { Size = new Vector3(0.08f, 0.05f, 0.14f) },
            MaterialOverride = strikeFaceMat,
            Position = new Vector3(0f, headY + 0.24f, 0f)
        });

        // Front & Back tapered octagonal cheek bevels leading to twin gleaming hardened striking faces!
        foreach (float sign in new[] { -1f, 1f })
        {
            // Mid tapered octagonal cheek
            _hammerPivot.AddChild(new MeshInstance3D
            {
                Name = sign < 0 ? "FrontBevelCheek" : "BackBevelCheek",
                Mesh = new CylinderMesh
                {
                    TopRadius = sign < 0 ? 0.19f : 0.24f,
                    BottomRadius = sign < 0 ? 0.24f : 0.19f,
                    Height = 0.24f,
                    RadialSegments = 8
                },
                MaterialOverride = chamferMat,
                Position = new Vector3(0f, headY, sign * 0.28f),
                RotationDegrees = new Vector3(90f, 0f, 22.5f)
            });
            // Polished chamfered hardened steel striking crown
            _hammerPivot.AddChild(new MeshInstance3D
            {
                Name = sign < 0 ? "FrontStrikeCrown" : "BackStrikeCrown",
                Mesh = new CylinderMesh
                {
                    TopRadius = sign < 0 ? 0.155f : 0.19f,
                    BottomRadius = sign < 0 ? 0.19f : 0.155f,
                    Height = 0.085f,
                    RadialSegments = 8
                },
                MaterialOverride = strikeFaceMat,
                Position = new Vector3(0f, headY, sign * 0.435f),
                RotationDegrees = new Vector3(90f, 0f, 22.5f)
            });
        }

        // 3. Crisp translucent kinetic swing-arc swoosh ribbon (lights up brightly during the downswing!)
        _swooshMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            AlbedoColor = new Color(1.0f, 0.90f, 0.68f, 0.0f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.80f, 0.42f),
            EmissionEnergyMultiplier = 2.6f
        };
        _swooshArc = new MeshInstance3D
        {
            Name = "SwingSwooshArc",
            Mesh = BuildSwooshArcMesh(),
            MaterialOverride = _swooshMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        _hammerAnchor.AddChild(_swooshArc);
    }

    private static ArrayMesh BuildSwooshArcMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        const int segs = 16;
        const float rInner = 1.25f;
        const float rOuter = 2.02f;
        const float startDeg = -58f;
        const float endDeg = 28f;

        for (int i = 0; i < segs; i++)
        {
            float t0 = i / (float)segs;
            float t1 = (i + 1) / (float)segs;
            float a0 = Mathf.DegToRad(Mathf.Lerp(startDeg, endDeg, t0));
            float a1 = Mathf.DegToRad(Mathf.Lerp(startDeg, endDeg, t1));

            // Arc sweeps in local Y-Z plane (matching -X pivot rotation around handle base!)
            Vector3 p0In = new(0f, MathF.Cos(a0) * rInner, -MathF.Sin(a0) * rInner);
            Vector3 p0Out = new(0f, MathF.Cos(a0) * rOuter, -MathF.Sin(a0) * rOuter);
            Vector3 p1In = new(0f, MathF.Cos(a1) * rInner, -MathF.Sin(a1) * rInner);
            Vector3 p1Out = new(0f, MathF.Cos(a1) * rOuter, -MathF.Sin(a1) * rOuter);

            st.SetNormal(Vector3.Right);
            st.AddVertex(p0In); st.AddVertex(p0Out); st.AddVertex(p1Out);
            st.AddVertex(p0In); st.AddVertex(p1Out); st.AddVertex(p1In);
        }
        return st.Commit();
    }

    private void BuildImpactVfx()
    {
        var sparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.78f, 0.28f),
            EmissionEnergyMultiplier = 6.0f
        };
        var grad = new Gradient();
        grad.SetOffset(0, 0.0f);
        grad.SetColor(0, new Color(1.0f, 0.98f, 0.80f, 1.0f));
        grad.SetOffset(1, 1.0f);
        grad.SetColor(1, new Color(1.0f, 0.36f, 0.04f, 0.0f));

        _impactSparks = new CpuParticles3D
        {
            Name = "SledgeImpactSparks",
            Amount = 48,
            Lifetime = 0.48f,
            OneShot = true,
            Explosiveness = 0.95f,
            Emitting = false,
            LocalCoords = false,
            Mesh = new BoxMesh { Size = new Vector3(0.055f, 0.055f, 0.20f), Material = sparkMat },
            Direction = Vector3.Up,
            Spread = 78f,
            Gravity = new Vector3(0f, -14.0f, 0f),
            InitialVelocityMin = 5.0f,
            InitialVelocityMax = 12.5f,
            ColorRamp = grad
        };
        AddChild(_impactSparks);

        _impactRingMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(1.0f, 0.88f, 0.56f, 0.0f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.76f, 0.32f),
            EmissionEnergyMultiplier = 3.2f
        };
        _impactRing = new MeshInstance3D
        {
            Name = "SledgeImpactRing",
            Mesh = new TorusMesh { InnerRadius = 0.82f, OuterRadius = 1.0f, Rings = 24, RingSegments = 8 },
            MaterialOverride = _impactRingMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_impactRing);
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
        _swooshArc.Visible = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _holdingSwing = false;
        _swingInProgress = false;
        _scriptedOverride = false;
        _hammerAnchor.Visible = false;
        _swooshArc.Visible = false;
        _impactRing.Visible = false;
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
        UpdateImpactRing(simDt);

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
            _hammerAnchor.Visible = false;
            _gizmo.Clear();
            return;
        }

        Vector3 swingDir = (-aimNorm).LengthSquared() > 0.1f ? (-aimNorm).Normalized() : (aimPos - camera.GlobalPosition).Normalized();
        PoseHammerAt(aimPos, swingDir, swingAngleDeg: -24f);
        _swooshArc.Visible = false;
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
        PoseHammerAt(targetPos, swingDir, swingAngleDeg: -28f);
        _swooshArc.Visible = false;
        DrawTargetRing(targetPos, -swingDir, isHeavy);
    }

    public void ClearScriptedHover()
    {
        _scriptedOverride = false;
        if (!_swingInProgress)
            _hammerAnchor.Visible = false;
        _swooshArc.Visible = false;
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
        float simDt = MathF.Min(dt, 1.0f / 24.0f);
        UpdateImpactRing(simDt);
        if (_swingInProgress && _scriptedOverride)
            StepSwing(simDt);
    }

    private void StepSwing(float dt)
    {
        _swingElapsed += dt;
        float u = Math.Clamp(_swingElapsed / _swingDuration, 0f, 1f);
        float angleDeg = SledgeMath.EvaluateSwingAngleDeg(u);
        PoseHammerAt(_swingHitPos, _swingDir, angleDeg);

        // Luminous motion-arc swoosh during explosive downswing & strike (u = 0.24..0.58)
        if (u >= 0.24f && u <= 0.58f)
        {
            float sw = u < 0.41f
                ? (u - 0.24f) / 0.17f
                : 1.0f - (u - 0.41f) / 0.17f;
            _swooshArc.Visible = true;
            _swooshMat.AlbedoColor = new Color(1.0f, _swingIsHeavy ? 0.72f : 0.90f, _swingIsHeavy ? 0.34f : 0.68f, Math.Clamp(sw * (_swingIsHeavy ? 0.58f : 0.38f), 0f, 0.65f));
        }
        else
        {
            _swooshArc.Visible = false;
        }

        if (!_impactFired && u >= SledgeMath.ImpactNormalizedTime)
        {
            _impactFired = true;
            ExecuteImpact();
        }

        if (u >= 1.0f)
        {
            _swingInProgress = false;
            _swooshArc.Visible = false;
            if (!_isActive && !_scriptedOverride)
                _hammerAnchor.Visible = false;
        }
    }

    private void UpdateImpactRing(float dt)
    {
        if (_impactRingAge > 0.28f)
        {
            _impactRing.Visible = false;
            return;
        }
        _impactRingAge += dt;
        float u = Math.Clamp(_impactRingAge / 0.28f, 0f, 1f);
        float r = Mathf.Lerp(0.22f, _swingIsHeavy ? 1.35f : 0.92f, 1.0f - (1.0f - u) * (1.0f - u));
        _impactRing.Scale = new Vector3(r, 0.08f, r);
        _impactRingMat.AlbedoColor = new Color(1.0f, 0.86f, 0.52f, (1.0f - u) * 0.72f);
        _impactRing.Visible = true;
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

        ToolController.Instance?.C4?.ApplyExternalForce(_swingHitPos, _swingIsHeavy ? 2.2f : 1.5f, forceStrength: _swingIsHeavy ? 280f : 160f);

        // Position expanding impact shock ring flat against the struck surface!
        Vector3 n = -_swingDir;
        Vector3 upRef = MathF.Abs(n.Dot(Vector3.Up)) < 0.95f ? Vector3.Up : Vector3.Right;
        Vector3 tRight = upRef.Cross(n).Normalized();
        Vector3 tFwd = n.Cross(tRight).Normalized();
        _impactRing.GlobalPosition = _swingHitPos + n * 0.06f;
        _impactRing.Basis = new Basis(tRight, n, tFwd);
        _impactRingAge = 0f;
        _impactRing.Visible = true;

        _impactSparks.GlobalPosition = _swingHitPos - _swingDir * 0.08f;
        _impactSparks.Direction = (-_swingDir * 0.6f + Vector3.Up * 0.7f).Normalized();
        _impactSparks.Amount = _swingIsHeavy ? 54 : 32;
        _impactSparks.Restart();
        _impactSparks.Emitting = true;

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
        Vector3 fwd = new(swingDir.X, 0f, swingDir.Z);
        if (fwd.LengthSquared() < 1e-4f) fwd = Vector3.Forward;
        fwd = fwd.Normalized();
        Vector3 right = fwd.Cross(Vector3.Up).Normalized();
        Vector3 up = right.Cross(fwd).Normalized();

        // Heroic diagonal overhead-side demolition swing stance (pivoting above ground cleanly in front & right of target!)
        // At impact (+26°), the heavy steel head slams squarely into hitPos while keeping the full handle elevated & readable!
        Vector3 anchorOffset = -fwd * 1.48f + right * 0.62f + up * (-0.38f);
        Vector3 anchorPos = hitPos + anchorOffset;
        if (anchorPos.Y < 0.42f) anchorPos.Y = 0.42f; // Never poke awkwardly out of the floor!

        _hammerAnchor.GlobalPosition = anchorPos;
        var baseBasis = new Basis(right, up, -fwd);
        // Tilt the swing plane 32° diagonally like a real two-handed demolition sledgehammer swing!
        _hammerAnchor.Basis = baseBasis * new Basis(Vector3.Forward, Mathf.DegToRad(32f));
        _hammerPivot.RotationDegrees = new Vector3(-swingAngleDeg, 0f, 0f);
        _hammerAnchor.Visible = true;
    }

    private void DrawTargetRing(Vector3 target, Vector3 normal, bool isHeavy)
    {
        _gizmo.Clear();
        float r = isHeavy ? SledgeMath.HeavyRadiusMeters : SledgeMath.NormalRadiusMeters;
        Color col = isHeavy ? new Color(1.0f, 0.56f, 0.14f, 0.92f) : new Color(0.92f, 0.94f, 0.98f, 0.85f);
        Vector3 n = normal.LengthSquared() > 0.01f ? normal.Normalized() : Vector3.Up;
        _gizmo.AddRing(target + n * 0.04f, n, r, 24, col, 0.045f);
        _gizmo.Commit();
    }
}
