using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Reference-matched 3D Classic 10-lb Forged Demolition Sledgehammer (replicated 1:1 from ref_sledgehammer_3d):
/// - Straight oval oiled hickory hardwood shaft with procedural wood-grain texture &amp; subtle butt flare.
/// - Matte dark-charcoal rubberized overstrike neck collar snugly joining shaft to head.
/// - Drop-forged matte black cast-steel double-faced octagonal sledge head with wide central eye boss,
///   stepped waist shoulders, crisp brushed-silver machined bevel chamfers, twin flat striking faces,
///   and a flush oval wood eye plug locked with a bright steel top wedge pin!
/// - Left-Click (or hold): fast crisp smash · Right-Click: Heavy Overhead Smash (1.5× radius, 1.8× punch).
/// </summary>
public partial class SledgehammerTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Sledgehammer;

    private static ImageTexture? _sharedHickoryGrainTex;
    private static ImageTexture? _sharedForgedIronTex;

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

    private bool _scriptedOverride;

    public bool IsScriptedOverride => _scriptedOverride;

    public override void _Ready()
    {
        Name = "SledgehammerTool";
        _gizmo = new GizmoCanvas("SledgeTargetGizmo");
        AddChild(_gizmo.Instance);

        EnsureProceduralTextures();
        BuildReferenceSledgehammerModel();
        BuildImpactSparks();
        _hammerAnchor.Visible = false;
    }

    private static void EnsureProceduralTextures()
    {
        if (_sharedHickoryGrainTex == null)
        {
            const int w = 64, h = 128;
            var img = Image.CreateEmpty(w, h, false, Image.Format.Rgb8);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float u = x / (float)w;
                    float v = y / (float)h;
                    // Authentic vertical hickory wood-grain fibers & subtle cathedral rings
                    float grain = MathF.Sin(u * 48.0f + MathF.Sin(v * 9.0f) * 1.8f) * 0.5f + 0.5f;
                    float fine = MathF.Sin(u * 130.0f + v * 6.0f) * 0.5f + 0.5f;
                    float streak = grain * 0.65f + fine * 0.35f;
                    float r = Mathf.Lerp(0.50f, 0.76f, streak);
                    float g = Mathf.Lerp(0.34f, 0.56f, streak);
                    float b = Mathf.Lerp(0.20f, 0.35f, streak);
                    img.SetPixel(x, y, new Color(r, g, b));
                }
            }
            _sharedHickoryGrainTex = ImageTexture.CreateFromImage(img);
        }

        if (_sharedForgedIronTex == null)
        {
            const int s = 64;
            var img = Image.CreateEmpty(s, s, false, Image.Format.Rgb8);
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    int h = (x * 73856093) ^ (y * 19349663);
                    float n = ((h & 255) / 255.0f);
                    float val = Mathf.Lerp(0.14f, 0.24f, n);
                    img.SetPixel(x, y, new Color(val, val * 1.02f, val * 1.06f));
                }
            }
            _sharedForgedIronTex = ImageTexture.CreateFromImage(img);
        }
    }

    private void BuildReferenceSledgehammerModel()
    {
        _hammerAnchor = new Node3D { Name = "Sledgehammer3DAnchor" };
        AddChild(_hammerAnchor);

        _hammerPivot = new Node3D { Name = "SledgehammerSwingPivot" };
        _hammerAnchor.AddChild(_hammerPivot);

        // Reference-matched PBR materials (ref_sledgehammer_3d):
        var hickoryMat = new StandardMaterial3D
        {
            AlbedoTexture = _sharedHickoryGrainTex,
            Roughness = 0.64f,
            Metallic = 0.02f
        };
        var neckRubberMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.15f, 0.16f, 0.17f),
            Roughness = 0.86f,
            Metallic = 0.04f
        };
        var forgedHeadMat = new StandardMaterial3D
        {
            AlbedoTexture = _sharedForgedIronTex,
            Metallic = 0.72f,
            Roughness = 0.44f
        };
        var machinedSilverMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.76f, 0.79f, 0.82f),
            Metallic = 0.92f,
            Roughness = 0.22f
        };
        var wedgePinMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.82f, 0.84f, 0.87f),
            Metallic = 0.94f,
            Roughness = 0.18f
        };

        // Authentic 10-lb demolition sledgehammer proportions (scaled cleanly ~1.72m tall for crisp isometric readability!):
        // Oval handle scale: narrower side-to-side (X=0.82), slightly deeper front-to-back (Z=1.18) just like real hickory!
        var shaftRoot = new Node3D { Name = "OvalHickoryHandle", Scale = new Vector3(0.82f, 1.0f, 1.18f) };
        _hammerPivot.AddChild(shaftRoot);

        // 1. Subtle ergonomic flared butt end at the bottom of the hickory handle (no chunky black rubber grip!)
        shaftRoot.AddChild(new MeshInstance3D
        {
            Name = "HandleButtFlare",
            Mesh = new CylinderMesh { TopRadius = 0.056f, BottomRadius = 0.072f, Height = 0.16f, RadialSegments = 14 },
            MaterialOverride = hickoryMat,
            Position = new Vector3(0f, 0.09f, 0f)
        });
        // Rounded wooden pommel cap
        shaftRoot.AddChild(new MeshInstance3D
        {
            Name = "HandleButtCap",
            Mesh = new SphereMesh { Radius = 0.070f, Height = 0.045f, RadialSegments = 14, Rings = 6 },
            MaterialOverride = hickoryMat,
            Position = new Vector3(0f, 0.015f, 0f)
        });
        // Long straight oiled hickory shaft
        shaftRoot.AddChild(new MeshInstance3D
        {
            Name = "HandleMainShaft",
            Mesh = new CylinderMesh { TopRadius = 0.064f, BottomRadius = 0.056f, Height = 1.08f, RadialSegments = 14 },
            MaterialOverride = hickoryMat,
            Position = new Vector3(0f, 0.71f, 0f)
        });
        // Matte dark-charcoal rubberized overstrike neck collar right under the forged head (exact ref_sledgehammer_3d look!)
        shaftRoot.AddChild(new MeshInstance3D
        {
            Name = "OverstrikeNeckCollar",
            Mesh = new CylinderMesh { TopRadius = 0.088f, BottomRadius = 0.072f, Height = 0.30f, RadialSegments = 14 },
            MaterialOverride = neckRubberMat,
            Position = new Vector3(0f, 1.40f, 0f)
        });

        // 2. Drop-Forged Double-Faced Octagonal Steel Head (dense, squat industrial 10-lb silhouette from ref_sledgehammer_3d!)
        const float headY = 1.66f;
        // Wide central forged eye boss (thicker square-octagonal waist gripping the handle)
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "ForgedCenterEyeBoss",
            Mesh = new CylinderMesh { TopRadius = 0.215f, BottomRadius = 0.215f, Height = 0.24f, RadialSegments = 8 },
            MaterialOverride = forgedHeadMat,
            Position = new Vector3(0f, headY, 0f),
            RotationDegrees = new Vector3(90f, 0f, 22.5f)
        });
        // Subtle raised top & bottom cheek flats on the central boss
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "ForgedCheekBoss",
            Mesh = new BoxMesh { Size = new Vector3(0.36f, 0.37f, 0.22f) },
            MaterialOverride = forgedHeadMat,
            Position = new Vector3(0f, headY, 0f)
        });

        // Symmetrical front (-Z) & back (+Z) octagonal forged polls + brushed silver chamfered striking faces!
        foreach (float sign in new[] { -1f, 1f })
        {
            // Step transition shoulder from center boss into octagonal poll
            _hammerPivot.AddChild(new MeshInstance3D
            {
                Name = sign < 0 ? "FrontShoulder" : "BackShoulder",
                Mesh = new CylinderMesh
                {
                    TopRadius = sign < 0 ? 0.188f : 0.212f,
                    BottomRadius = sign < 0 ? 0.212f : 0.188f,
                    Height = 0.055f,
                    RadialSegments = 8
                },
                MaterialOverride = forgedHeadMat,
                Position = new Vector3(0f, headY, sign * 0.145f),
                RotationDegrees = new Vector3(90f, 0f, 22.5f)
            });
            // Octagonal drop-forged dark iron poll body
            _hammerPivot.AddChild(new MeshInstance3D
            {
                Name = sign < 0 ? "FrontOctagonalPoll" : "BackOctagonalPoll",
                Mesh = new CylinderMesh { TopRadius = 0.188f, BottomRadius = 0.188f, Height = 0.18f, RadialSegments = 8 },
                MaterialOverride = forgedHeadMat,
                Position = new Vector3(0f, headY, sign * 0.26f),
                RotationDegrees = new Vector3(90f, 0f, 22.5f)
            });
            // Crisp silver machined 45° chamfer bevel + flat polished striking face (iconic ref_sledgehammer_3d highlight!)
            _hammerPivot.AddChild(new MeshInstance3D
            {
                Name = sign < 0 ? "FrontMachinedBevel" : "BackMachinedBevel",
                Mesh = new CylinderMesh
                {
                    TopRadius = sign < 0 ? 0.152f : 0.186f,
                    BottomRadius = sign < 0 ? 0.186f : 0.152f,
                    Height = 0.048f,
                    RadialSegments = 16
                },
                MaterialOverride = machinedSilverMat,
                Position = new Vector3(0f, headY, sign * 0.372f),
                RotationDegrees = new Vector3(90f, 0f, 0f)
            });
        }

        // 3. Flush Oval Wooden Eye Plug + Bright Silver Steel Wedge Pin on the very top of the head!
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "TopWoodEyePlug",
            Mesh = new CylinderMesh { TopRadius = 0.068f, BottomRadius = 0.068f, Height = 0.022f, RadialSegments = 14 },
            MaterialOverride = hickoryMat,
            Position = new Vector3(0f, headY + 0.190f, 0f),
            Scale = new Vector3(0.82f, 1.0f, 1.25f)
        });
        _hammerPivot.AddChild(new MeshInstance3D
        {
            Name = "TopSteelWedgePin",
            Mesh = new BoxMesh { Size = new Vector3(0.018f, 0.026f, 0.135f) },
            MaterialOverride = wedgePinMat,
            Position = new Vector3(0f, headY + 0.193f, 0f)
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
        grad.SetColor(0, new Color(1.0f, 0.98f, 0.80f, 1.0f));
        grad.SetOffset(1, 1.0f);
        grad.SetColor(1, new Color(1.0f, 0.36f, 0.04f, 0.0f));

        _impactSparks = new CpuParticles3D
        {
            Name = "SledgeImpactSparks",
            Amount = 42,
            Lifetime = 0.44f,
            OneShot = true,
            Explosiveness = 0.95f,
            Emitting = false,
            LocalCoords = false,
            Mesh = new BoxMesh { Size = new Vector3(0.048f, 0.048f, 0.18f), Material = sparkMat },
            Direction = Vector3.Up,
            Spread = 75f,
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
            _hammerAnchor.Visible = false;
            _gizmo.Clear();
            return;
        }

        Vector3 swingDir = (-aimNorm).LengthSquared() > 0.1f ? (-aimNorm).Normalized() : (aimPos - camera.GlobalPosition).Normalized();
        PoseHammerAt(aimPos, swingDir, swingAngleDeg: -22f);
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
        PoseHammerAt(targetPos, swingDir, swingAngleDeg: -24f);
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

        ToolController.Instance?.C4?.ApplyExternalForce(_swingHitPos, _swingIsHeavy ? 2.2f : 1.5f, forceStrength: _swingIsHeavy ? 280f : 160f);

        _impactSparks.GlobalPosition = _swingHitPos - _swingDir * 0.08f;
        _impactSparks.Direction = (-_swingDir * 0.6f + Vector3.Up * 0.7f).Normalized();
        _impactSparks.Amount = _swingIsHeavy ? 48 : 28;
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

        // Natural two-handed angled overhead demolition swing stance — clear full silhouette in isometric view!
        Vector3 anchorOffset = -fwd * 1.28f + right * 0.56f + up * (-0.28f);
        Vector3 anchorPos = hitPos + anchorOffset;
        if (anchorPos.Y < 0.45f) anchorPos.Y = 0.45f;

        _hammerAnchor.GlobalPosition = anchorPos;
        var baseBasis = new Basis(right, up, -fwd);
        _hammerAnchor.Basis = baseBasis * new Basis(Vector3.Forward, Mathf.DegToRad(28f));
        _hammerPivot.RotationDegrees = new Vector3(-swingAngleDeg, 0f, 0f);
        _hammerAnchor.Visible = true;
    }

    private void DrawTargetRing(Vector3 target, Vector3 normal, bool isHeavy)
    {
        _gizmo.Clear();
        float r = isHeavy ? SledgeMath.HeavyRadiusMeters : SledgeMath.NormalRadiusMeters;
        Color col = isHeavy ? new Color(1.0f, 0.56f, 0.14f, 0.85f) : new Color(0.90f, 0.92f, 0.96f, 0.72f);
        Vector3 n = normal.LengthSquared() > 0.01f ? normal.Normalized() : Vector3.Up;
        _gizmo.AddRing(target + n * 0.04f, n, r, 24, col, 0.035f);
        _gizmo.Commit();
    }
}
