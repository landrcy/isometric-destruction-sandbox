using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool [0] Plasma Saw (hotkey 0):
/// - Left-click &amp; hold-drag: continuous superheated cyan-white plasma cutting blade that slices clean
///   surgical kerfs through Glass (ripple cascade), Wood/Trees (fast + ignites edges), Brick, Concrete/Rebar,
///   and even Structural Steel (intense white-hot molten spark shower!).
/// - Right-click drag &amp; release: straight Laser Plane Slice — drags a glowing cyan cutting guide between
///   two points and sweeps a blazing plasma blade cleanly across the entire line.
/// - Press R (or HUD toggle): switch Precision (0.22m) vs. Heavy (0.36m) kerf width.
/// </summary>
public partial class PlasmaSawTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.PlasmaSaw;

    private const int SparkPoolSize = 160;
    private const int MoltenBeadPoolSize = 112;
    private const float CutTickIntervalSec = 0.032f;
    private const float AudioCrackIntervalSec = 0.075f;

    private struct PlasmaSpark
    {
        public bool Active;
        public Vector3 Pos;
        public Vector3 Vel;
        public float Age;
        public float Lifetime;
        public float Size;
        public Color HotColor;
        public Color CoolColor;
    }

    private struct MoltenBead
    {
        public bool Active;
        public Vector3 Pos;
        public float Age;
        public float Lifetime;
        public float Scale;
    }

    private sealed class ActiveLaserSweep
    {
        public Vector3 Start;
        public Vector3 End;
        public Vector3 PlungeDir;
        public float KerfRadius;
        public float Progress;
        public float TotalLength;
        public float LastCutDistance;
    }

    private GizmoCanvas _gizmo = null!;
    private MeshInstance3D _emitterNode = null!;
    private MeshInstance3D _bladeDisc = null!;
    private MeshInstance3D _bladeCoreDisc = null!;
    private OmniLight3D _cutLight = null!;
    private MultiMeshInstance3D _sparkMeshInst = null!;
    private MultiMesh _sparkMultiMesh = null!;
    private MultiMeshInstance3D _beadMeshInst = null!;
    private MultiMesh _beadMultiMesh = null!;

    private readonly PlasmaSpark[] _sparks = new PlasmaSpark[SparkPoolSize];
    private readonly MoltenBead[] _beads = new MoltenBead[MoltenBeadPoolSize];
    private int _sparkCursor;
    private int _beadCursor;
    private readonly List<ActiveLaserSweep> _activeSweeps = new(4);
    private readonly Random _rng = new(4207);

    private bool _isActive;
    private bool _heavyKerf;
    private bool _isCuttingHeld;
    private bool _isLaserDragHeld;
    private Vector3 _laserDragStart;
    private Vector3 _laserDragEnd;
    private Vector3 _laserDragNormal = Vector3.Up;

    private Vector3 _lastCutPos;
    private Vector3 _lastCutNormal = Vector3.Up;
    private bool _hasLastCutPos;
    private Vector3 _currentBeamStart;
    private Vector3 _currentBeamHit;
    private Vector3 _currentBeamNormal = Vector3.Up;
    private bool _beamVisualActive;
    private float _beamHoldFade;

    // Scripted showcase override
    private bool _scriptedCutActive;
    private Vector3 _scriptedPos;
    private Vector3 _scriptedPlungeDir = Vector3.Forward;
    private Vector3 _scriptedNormal = Vector3.Up;
    private bool _scriptedPreviewLineActive;
    private Vector3 _scriptedPreviewA;
    private Vector3 _scriptedPreviewB;

    private float _cutTimer;
    private float _audioTimer;
    private float _animTime;

    public bool IsHeavyKerf => _heavyKerf;
    public bool IsCutting => _isCuttingHeld || _scriptedCutActive || _activeSweeps.Count > 0;
    public bool IsScriptedOverride => _scriptedCutActive || _scriptedPreviewLineActive || _activeSweeps.Count > 0;
    public event Action<bool>? KerfModeChanged;

    public float ActiveKerfRadiusMeters => _heavyKerf
        ? PlasmaSawMath.HeavyKerfRadiusMeters
        : PlasmaSawMath.PrecisionKerfRadiusMeters;

    public override void _Ready()
    {
        Name = "PlasmaSawTool";
        _gizmo = new GizmoCanvas("PlasmaSawGizmo");
        AddChild(_gizmo.Instance);

        BuildVisualNodes();
    }

    private void BuildVisualNodes()
    {
        // 1. Hovering industrial plasma emitter ring/nozzle
        var emitterMesh = new CylinderMesh
        {
            TopRadius = 0.14f,
            BottomRadius = 0.08f,
            Height = 0.24f,
            RadialSegments = 12
        };
        var emitterMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.16f, 0.20f, 0.26f),
            Metallic = 0.85f,
            Roughness = 0.28f,
            EmissionEnabled = true,
            Emission = new Color(0.08f, 0.84f, 1.0f),
            EmissionEnergyMultiplier = 1.6f
        };
        _emitterNode = new MeshInstance3D
        {
            Name = "PlasmaEmitterNozzle",
            Mesh = emitterMesh,
            MaterialOverride = emitterMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_emitterNode);

        // 2. Spinning glowing electric-cyan plasma saw blade disc
        var bladeMesh = new CylinderMesh
        {
            TopRadius = 0.44f,
            BottomRadius = 0.44f,
            Height = 0.032f,
            RadialSegments = 20
        };
        var bladeMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.16f, 0.92f, 1.0f, 0.85f),
            EmissionEnabled = true,
            Emission = new Color(0.24f, 0.95f, 1.0f),
            EmissionEnergyMultiplier = 3.2f,
            NoDepthTest = false
        };
        _bladeDisc = new MeshInstance3D
        {
            Name = "PlasmaBladeOuterDisc",
            Mesh = bladeMesh,
            MaterialOverride = bladeMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_bladeDisc);

        var coreMesh = new CylinderMesh
        {
            TopRadius = 0.24f,
            BottomRadius = 0.24f,
            Height = 0.052f,
            RadialSegments = 16
        };
        var coreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.92f, 0.99f, 1.0f, 0.95f),
            EmissionEnabled = true,
            Emission = new Color(0.88f, 0.98f, 1.0f),
            EmissionEnergyMultiplier = 4.4f
        };
        _bladeCoreDisc = new MeshInstance3D
        {
            Name = "PlasmaBladeCoreDisc",
            Mesh = coreMesh,
            MaterialOverride = coreMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_bladeCoreDisc);

        // 3. Dynamic cyan-white point light illuminating the cut kerf & nearby walls
        _cutLight = new OmniLight3D
        {
            Name = "PlasmaCutLight",
            LightColor = new Color(0.42f, 0.94f, 1.0f),
            LightEnergy = 4.2f,
            OmniRange = 6.5f,
            OmniAttenuation = 1.6f,
            ShadowEnabled = false,
            Visible = false
        };
        AddChild(_cutLight);

        // 4. Pooled incandescent spark streak MultiMesh
        var sparkBox = new BoxMesh { Size = new Vector3(0.032f, 0.032f, 0.24f) };
        var sparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add
        };
        _sparkMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = sparkBox,
            InstanceCount = SparkPoolSize,
            VisibleInstanceCount = 0
        };
        _sparkMeshInst = new MultiMeshInstance3D
        {
            Name = "PlasmaSparksMultiMesh",
            Multimesh = _sparkMultiMesh,
            MaterialOverride = sparkMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_sparkMeshInst);

        // 5. Cooling molten edge glow beads clinging along freshly cut voxel rims
        var beadMesh = new SphereMesh { Radius = 0.075f, Height = 0.15f, RadialSegments = 8, Rings = 4 };
        var beadMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add
        };
        _beadMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = beadMesh,
            InstanceCount = MoltenBeadPoolSize,
            VisibleInstanceCount = 0
        };
        _beadMeshInst = new MultiMeshInstance3D
        {
            Name = "PlasmaMoltenBeadsMultiMesh",
            Multimesh = _beadMultiMesh,
            MaterialOverride = beadMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_beadMeshInst);
    }

    public void SetHeavyKerf(bool heavy, bool showToast = false)
    {
        if (_heavyKerf == heavy) return;
        _heavyKerf = heavy;
        KerfModeChanged?.Invoke(_heavyKerf);
        if (showToast)
        {
            SandboxServices.Instance?.NotifyStatusToast(_heavyKerf
                ? "Plasma Saw: Heavy Kerf (0.72m)"
                : "Plasma Saw: Precision Kerf (0.44m)");
        }
    }

    public void ToggleKerfMode()
    {
        SetHeavyKerf(!_heavyKerf, showToast: true);
        SandboxServices.Instance?.Audio?.PlayUiClick(_heavyKerf ? 0.92f : 1.18f);
    }

    public void OnActivated()
    {
        _isActive = true;
        _isCuttingHeld = false;
        _isLaserDragHeld = false;
        _hasLastCutPos = false;
        _beamVisualActive = false;
        _cutTimer = 0f;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _isCuttingHeld = false;
        _isLaserDragHeld = false;
        _hasLastCutPos = false;
        _beamVisualActive = false;
        _gizmo.Clear();
        HideActiveBeamNodes();
    }

    public void ClearActiveState()
    {
        _isCuttingHeld = false;
        _isLaserDragHeld = false;
        _scriptedCutActive = false;
        _scriptedPreviewLineActive = false;
        _hasLastCutPos = false;
        _beamVisualActive = false;
        _beamHoldFade = 0f;
        _activeSweeps.Clear();
        for (int i = 0; i < SparkPoolSize; i++) _sparks[i].Active = false;
        for (int i = 0; i < MoltenBeadPoolSize; i++) _beads[i].Active = false;
        _sparkMultiMesh.VisibleInstanceCount = 0;
        _beadMultiMesh.VisibleInstanceCount = 0;
        _gizmo.Clear();
        HideActiveBeamNodes();
    }

    private void HideActiveBeamNodes()
    {
        if (_emitterNode != null) _emitterNode.Visible = false;
        if (_bladeDisc != null) _bladeDisc.Visible = false;
        if (_bladeCoreDisc != null) _bladeCoreDisc.Visible = false;
        if (_cutLight != null) _cutLight.Visible = false;
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
            if (key.Keycode == Key.R)
            {
                ToggleKerfMode();
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (@event is InputEventMouseButton mb)
        {
            bool rewinding = SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false;

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    if (pointerOverUi || rewinding) return;
                    _isCuttingHeld = true;
                    _isLaserDragHeld = false;
                    _hasLastCutPos = false;
                    _cutTimer = 0f;
                    if (TryAimPlasmaTarget(camera, mb.Position, out Vector3 hitPos, out Vector3 hitNormal, out Vector3 rayDir))
                    {
                        ExecuteFreehandCutStep(hitPos, hitNormal, rayDir, CutTickIntervalSec);
                        _lastCutPos = hitPos;
                        _lastCutNormal = hitNormal;
                        _hasLastCutPos = true;
                    }
                    SandboxServices.Instance?.Audio?.PlayUiClick(1.32f);
                }
                else
                {
                    _isCuttingHeld = false;
                    _hasLastCutPos = false;
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                if (mb.Pressed)
                {
                    if (pointerOverUi || rewinding) return;
                    if (TryAimPlasmaTarget(camera, mb.Position, out Vector3 hitPos, out Vector3 hitNormal, out _))
                    {
                        _isLaserDragHeld = true;
                        _isCuttingHeld = false;
                        _laserDragStart = hitPos;
                        _laserDragEnd = hitPos;
                        _laserDragNormal = hitNormal;
                        SandboxServices.Instance?.Audio?.PlayUiClick(1.18f);
                    }
                }
                else if (_isLaserDragHeld)
                {
                    _isLaserDragHeld = false;
                    if (!rewinding && _laserDragStart.DistanceTo(_laserDragEnd) >= 0.35f)
                    {
                        Vector3 plungeDir = camera.GlobalBasis.Z * -1.0f;
                        if (plungeDir.LengthSquared() < 1e-4f) plungeDir = -_laserDragNormal;
                        StartLaserPlaneSlice(_laserDragStart, _laserDragEnd, plungeDir.Normalized(), ActiveKerfRadiusMeters);
                    }
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        _animTime += dt;
        UpdateSparksAndBeads(dt);
        UpdateActiveLaserSweeps(dt);

        if (!_isActive && !_scriptedCutActive && !_scriptedPreviewLineActive && _activeSweeps.Count == 0)
        {
            HideActiveBeamNodes();
            _gizmo.Clear();
            return;
        }

        _gizmo.Clear();
        bool suppressHover = SandboxServices.Instance?.SuppressToolHoverPreviews ?? false;

        if (_scriptedPreviewLineActive)
        {
            DrawLaserSliceGuide(_scriptedPreviewA, _scriptedPreviewB, Vector3.Up);
        }
        else if (_isLaserDragHeld)
        {
            Vector2 mousePos = GetViewport().GetMousePosition();
            if (TryAimPlasmaTarget(camera, mousePos, out Vector3 endPos, out _, out _))
            {
                Vector3 delta = endPos - _laserDragStart;
                if (delta.Length() > PlasmaSawMath.LaserSliceMaxLengthMeters)
                    endPos = _laserDragStart + delta.Normalized() * PlasmaSawMath.LaserSliceMaxLengthMeters;
                _laserDragEnd = endPos;
            }
            DrawLaserSliceGuide(_laserDragStart, _laserDragEnd, _laserDragNormal);
        }
        else if (_isActive && !suppressHover && !pointerOverUi && !_isCuttingHeld && _activeSweeps.Count == 0)
        {
            Vector2 mousePos = GetViewport().GetMousePosition();
            if (TryAimPlasmaTarget(camera, mousePos, out Vector3 hitPos, out Vector3 hitNormal, out _))
            {
                DrawHoverReticle(hitPos, hitNormal);
            }
        }

        if (_beamVisualActive)
        {
            _beamHoldFade = 1.0f;
            RenderActivePlasmaBeam(_currentBeamStart, _currentBeamHit, _currentBeamNormal, 1.0f);
        }
        else if (_beamHoldFade > 0.01f)
        {
            _beamHoldFade = Mathf.Max(0f, _beamHoldFade - dt * 7.5f);
            RenderActivePlasmaBeam(_currentBeamStart, _currentBeamHit, _currentBeamNormal, _beamHoldFade);
        }
        else
        {
            HideActiveBeamNodes();
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (_cutTimer > 0f) _cutTimer = MathF.Max(0f, _cutTimer - dt);
        if (_audioTimer > 0f) _audioTimer = MathF.Max(0f, _audioTimer - dt);

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            _beamVisualActive = false;
            return;
        }

        if (_scriptedCutActive)
        {
            ExecuteFreehandCutStep(_scriptedPos, _scriptedNormal, _scriptedPlungeDir, MathF.Max(dt, CutTickIntervalSec));
            return;
        }

        if (!_isActive || !_isCuttingHeld)
        {
            if (_activeSweeps.Count == 0)
                _beamVisualActive = false;
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!TryAimPlasmaTarget(camera, mousePos, out Vector3 hitPos, out Vector3 hitNormal, out Vector3 rayDir))
        {
            _beamVisualActive = false;
            return;
        }

        if (_cutTimer > 0f && _hasLastCutPos && hitPos.DistanceTo(_lastCutPos) < PlasmaSawMath.MinDragSampleSpacingMeters)
        {
            _currentBeamHit = hitPos;
            _currentBeamNormal = hitNormal;
            _currentBeamStart = ComputeEmitterOrigin(hitPos, hitNormal, rayDir);
            _beamVisualActive = true;
            return;
        }

        float stepDt = MathF.Max(dt, CutTickIntervalSec);
        if (_hasLastCutPos && hitPos.DistanceTo(_lastCutPos) >= PlasmaSawMath.MinDragSampleSpacingMeters)
        {
            int steps = PlasmaSawMath.ComputeSweepSteps(ToNum(_lastCutPos), ToNum(hitPos));
            float subDt = stepDt / steps;
            for (int s = 1; s <= steps; s++)
            {
                float u = s / (float)steps;
                Vector3 samplePos = _lastCutPos.Lerp(hitPos, u);
                Vector3 sampleNorm = _lastCutNormal.Lerp(hitNormal, u).Normalized();
                ExecuteFreehandCutStep(samplePos, sampleNorm, rayDir, subDt, solveNow: s == steps);
            }
        }
        else
        {
            ExecuteFreehandCutStep(hitPos, hitNormal, rayDir, stepDt, solveNow: true);
        }

        _lastCutPos = hitPos;
        _lastCutNormal = hitNormal;
        _hasLastCutPos = true;
        _cutTimer = CutTickIntervalSec;
    }

    // =========================================================================
    // Public Scripted Showcase / Automation API
    // =========================================================================

    public void SetScriptedLaserPreview(Vector3 startWorld, Vector3 endWorld)
    {
        _scriptedPreviewLineActive = true;
        _scriptedPreviewA = startWorld;
        _scriptedPreviewB = endWorld;
    }

    public void ClearScriptedLaserPreview()
    {
        _scriptedPreviewLineActive = false;
    }

    public void SetScriptedFreehandCut(Vector3 hitPos, Vector3 surfaceNormal, Vector3 plungeDir, bool heavyKerf = false)
    {
        _heavyKerf = heavyKerf;
        _scriptedCutActive = true;
        _scriptedPos = hitPos;
        _scriptedNormal = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        _scriptedPlungeDir = plungeDir.LengthSquared() > 1e-4f ? plungeDir.Normalized() : -_scriptedNormal;
        _currentBeamHit = hitPos;
        _currentBeamNormal = _scriptedNormal;
        _currentBeamStart = ComputeEmitterOrigin(hitPos, _scriptedNormal, _scriptedPlungeDir);
        _beamVisualActive = true;
    }

    public void StopScriptedFreehandCut()
    {
        _scriptedCutActive = false;
        if (_activeSweeps.Count == 0)
            _beamVisualActive = false;
    }

    public void StartLaserPlaneSlice(Vector3 startWorld, Vector3 endWorld, Vector3 plungeDir, float kerfRadiusMeters)
    {
        float len = startWorld.DistanceTo(endWorld);
        if (len < 0.25f) return;

        _activeSweeps.Add(new ActiveLaserSweep
        {
            Start = startWorld,
            End = endWorld,
            PlungeDir = plungeDir.LengthSquared() > 1e-4f ? plungeDir.Normalized() : Vector3.Forward,
            KerfRadius = Mathf.Clamp(kerfRadiusMeters, 0.18f, 0.45f),
            Progress = 0f,
            TotalLength = len,
            LastCutDistance = -0.15f
        });
        SandboxServices.Instance?.Audio?.PlayUiClick(1.42f);
    }

    // =========================================================================
    // Core Cutting Execution & Sweeps
    // =========================================================================

    private void ExecuteFreehandCutStep(
        Vector3 hitPos,
        Vector3 hitNormal,
        Vector3 plungeDir,
        float stepDt,
        bool solveNow = true)
    {
        var services = SandboxServices.Instance;
        IVoxelSandboxEngine? voxel = services?.Structural as IVoxelSandboxEngine;
        if (voxel == null) return;

        Vector3 dir = plungeDir.LengthSquared() > 1e-4f ? plungeDir.Normalized() : -hitNormal.Normalized();
        float kerfR = ActiveKerfRadiusMeters;
        float plungeDepth = PlasmaSawMath.DefaultPlungeDepthMeters;

        Vector3 segStart = hitPos - dir * 0.12f;
        Vector3 segEnd = hitPos + dir * plungeDepth;
        float energy = PlasmaSawMath.BasePlasmaPowerPerSec * MathF.Max(0.025f, stepDt);

        int cutCount = voxel.ApplyPlasmaSawCut(
            segStart,
            segEnd,
            kerfR,
            energy,
            out VoxelMaterial domMat,
            out int damagedCount,
            solveConnectivityNow: solveNow);

        _currentBeamHit = hitPos;
        _currentBeamNormal = hitNormal;
        _currentBeamStart = ComputeEmitterOrigin(hitPos, hitNormal, dir);
        _beamVisualActive = true;

        bool activeContact = cutCount > 0 || damagedCount > 0;
        if (activeContact)
        {
            bool highSpark = PlasmaSawMath.IsHighSparkMaterial(domMat);
            int sparkCount = highSpark ? 11 : (domMat == VoxelMaterial.Glass ? 6 : 7);
            SpawnSparksAt(hitPos, hitNormal, domMat, sparkCount);
            SpawnMoltenBead(hitPos + hitNormal * 0.04f, kerfR * 0.55f);

            if (cutCount > 2)
                services?.Camera?.AddTrauma(Mathf.Clamp(0.015f + cutCount * 0.0012f, 0.015f, 0.055f));

            PlayPlasmaCutAudio(hitPos, domMat);
        }
        else
        {
            // Light idle plasma crackle sparks even when skimming empty air/floor
            SpawnSparksAt(hitPos, hitNormal, VoxelMaterial.Air, 2);
        }
    }

    private void UpdateActiveLaserSweeps(float dt)
    {
        if (_activeSweeps.Count == 0) return;

        var services = SandboxServices.Instance;
        IVoxelSandboxEngine? voxel = services?.Structural as IVoxelSandboxEngine;
        if (voxel == null || (services?.TimeRewind?.IsRewinding ?? false))
        {
            _activeSweeps.Clear();
            return;
        }

        for (int i = _activeSweeps.Count - 1; i >= 0; i--)
        {
            ActiveLaserSweep sweep = _activeSweeps[i];
            float prevDist = sweep.Progress;
            float nextDist = MathF.Min(sweep.TotalLength, sweep.Progress + PlasmaSawMath.LaserSliceSweepSpeedMps * dt);
            sweep.Progress = nextDist;

            int subSteps = Math.Clamp((int)MathF.Ceiling((nextDist - prevDist) / 0.14f), 1, 14);
            Vector3 lastSample = sweep.Start.Lerp(sweep.End, nextDist / MathF.Max(0.01f, sweep.TotalLength));

            for (int s = 1; s <= subSteps; s++)
            {
                float d = Mathf.Lerp(prevDist, nextDist, s / (float)subSteps);
                float u = d / MathF.Max(0.01f, sweep.TotalLength);
                Vector3 pt = sweep.Start.Lerp(sweep.End, u);
                Vector3 segStart = pt - sweep.PlungeDir * 0.25f;
                Vector3 segEnd = pt + sweep.PlungeDir * PlasmaSawMath.LaserSlicePlungeDepthMeters;

                // Perform 2 high-energy passes per sample so even Reinforced Concrete & Structural Steel slice cleanly!
                int cut = voxel.ApplyPlasmaSawCut(
                    segStart,
                    segEnd,
                    sweep.KerfRadius,
                    PlasmaSawMath.LaserSlicePowerPerPass,
                    out VoxelMaterial domMat,
                    out int damaged,
                    solveConnectivityNow: s == subSteps);

                if (cut > 0 || damaged > 0)
                {
                    SpawnSparksAt(pt, -sweep.PlungeDir, domMat, PlasmaSawMath.IsHighSparkMaterial(domMat) ? 9 : 5);
                    SpawnMoltenBead(pt - sweep.PlungeDir * 0.04f, sweep.KerfRadius * 0.62f);
                    PlayPlasmaCutAudio(pt, domMat);
                }
            }

            _currentBeamHit = lastSample;
            _currentBeamNormal = -sweep.PlungeDir;
            _currentBeamStart = ComputeEmitterOrigin(lastSample, -sweep.PlungeDir, sweep.PlungeDir);
            _beamVisualActive = true;
            DrawLaserSliceGuide(lastSample, sweep.End, -sweep.PlungeDir);

            if (sweep.Progress >= sweep.TotalLength - 0.01f)
            {
                services?.Camera?.AddTrauma(0.10f);
                _activeSweeps.RemoveAt(i);
                if (_activeSweeps.Count == 0 && !_isCuttingHeld && !_scriptedCutActive)
                    _beamVisualActive = false;
            }
        }
    }

    private void PlayPlasmaCutAudio(Vector3 worldPos, VoxelMaterial mat)
    {
        if (_audioTimer > 0f) return;
        _audioTimer = AudioCrackIntervalSec;

        string bank = mat switch
        {
            VoxelMaterial.Glass => "glass",
            VoxelMaterial.StructuralSteel or VoxelMaterial.RebarSteel or VoxelMaterial.SheetMetal => "steel",
            VoxelMaterial.WoodPlank or VoxelMaterial.WoodBeam or VoxelMaterial.TreeBark => "wood",
            _ => "concrete"
        };
        SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
            bank,
            ToNum(worldPos),
            ImpulseEnergy: 12.5f,
            IsShatter: mat == VoxelMaterial.Glass));
    }

    private static Vector3 ComputeEmitterOrigin(Vector3 hitPos, Vector3 hitNormal, Vector3 plungeDir)
    {
        Vector3 back = plungeDir.LengthSquared() > 1e-4f ? -plungeDir.Normalized() : hitNormal.Normalized();
        Vector3 offset = (back * 1.45f + Vector3.Up * 1.35f).Normalized() * 2.15f;
        return hitPos + offset;
    }

    private bool TryAimPlasmaTarget(
        Camera3D camera,
        Vector2 screenPos,
        out Vector3 hitPos,
        out Vector3 hitNormal,
        out Vector3 rayDir)
    {
        rayDir = camera.ProjectRayNormal(screenPos);
        if (ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out hitPos, out hitNormal, out _))
            return true;

        hitNormal = Vector3.Up;
        return false;
    }

    // =========================================================================
    // 3D Plasma Beam, Spinning Blade, Molten Edge Beads & Spark Spray Rendering
    // =========================================================================

    private void RenderActivePlasmaBeam(Vector3 emitterPos, Vector3 hitPos, Vector3 surfaceNormal, float intensity)
    {
        Vector3 n = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        Vector3 dir = hitPos - emitterPos;
        float len = dir.Length();
        if (len < 0.05f) return;
        Vector3 dirN = dir / len;

        // 1. Hovering plasma emitter nozzle pointed directly at the cut point
        _emitterNode.Visible = true;
        _emitterNode.GlobalPosition = emitterPos;
        Vector3 upRef = MathF.Abs(dirN.Dot(Vector3.Up)) > 0.94f ? Vector3.Right : Vector3.Up;
        Basis aimBasis = Basis.LookingAt(dirN, upRef);
        // Cylinder local Y points along nozzle axis -> rotate -90° around X so +Y aligns with -Z (forward)
        _emitterNode.GlobalBasis = aimBasis * new Basis(Vector3.Right, Mathf.Pi * 0.5f);

        // 2. Spinning superheated plasma saw blade biting into the voxel surface!
        float bladeScale = (_heavyKerf ? 1.34f : 0.96f) * (0.94f + 0.08f * MathF.Sin(_animTime * 46f)) * intensity;
        _bladeDisc.Visible = true;
        _bladeCoreDisc.Visible = true;
        _bladeDisc.GlobalPosition = hitPos + n * 0.05f;
        _bladeCoreDisc.GlobalPosition = hitPos + n * 0.05f;

        // Orient saw disc vertically perpendicular to surface so it visibly slices INTO the wall/roof!
        Vector3 bladeAxis = dirN.Cross(Vector3.Up);
        if (bladeAxis.LengthSquared() < 1e-4f) bladeAxis = Vector3.Right;
        bladeAxis = bladeAxis.Normalized();
        Vector3 tangent = bladeAxis.Cross(n).Normalized();
        if (tangent.LengthSquared() < 1e-4f) tangent = Vector3.Forward;
        Vector3 bitangent = n.Cross(tangent).Normalized();
        Basis discBasis = new Basis(tangent, bladeAxis, bitangent);
        Basis spin = new Basis(Vector3.Up, _animTime * 34.0f);

        _bladeDisc.GlobalBasis = (discBasis * spin).Scaled(new Vector3(bladeScale, 1.0f, bladeScale));
        _bladeCoreDisc.GlobalBasis = (discBasis * spin).Scaled(new Vector3(bladeScale, 1.0f, bladeScale));

        // 3. Flickering cyan-white point light at the cut contact
        _cutLight.Visible = true;
        _cutLight.GlobalPosition = hitPos + n * 0.25f;
        float flicker = 0.85f + 0.30f * MathF.Sin(_animTime * 54f + 0.7f);
        _cutLight.LightEnergy = 4.6f * intensity * flicker;

        // 4. Layered volumetric plasma beam + electric plasma lightning filaments via GizmoCanvas
        Color outerCyan = new(0.06f, 0.86f, 1.0f, 0.78f * intensity);
        Color midCyan = new(0.38f, 0.95f, 1.0f, 0.92f * intensity);
        Color hotWhite = new(0.95f, 0.99f, 1.0f, 0.98f * intensity);
        Color moltenRim = new(1.0f, 0.62f, 0.16f, 0.82f * intensity);

        // Build perpendicular frame around beam for thick volumetric multi-line core
        Vector3 sideA = dirN.Cross(upRef).Normalized();
        Vector3 sideB = dirN.Cross(sideA).Normalized();
        float rOuter = (_heavyKerf ? 0.13f : 0.085f) * intensity;
        float rCore = rOuter * 0.42f;

        // Central white-hot core + outer cyan sheath
        _gizmo.AddLine(emitterPos, hitPos, hotWhite);
        for (int k = 0; k < 6; k++)
        {
            float ang = (k / 6.0f) * Mathf.Tau + _animTime * 14f;
            Vector3 offO = (sideA * MathF.Cos(ang) + sideB * MathF.Sin(ang)) * rOuter;
            Vector3 offC = (sideA * MathF.Cos(ang) + sideB * MathF.Sin(ang)) * rCore;
            _gizmo.AddLine(emitterPos + offO * 0.5f, hitPos + offO, outerCyan);
            _gizmo.AddLine(emitterPos + offC * 0.6f, hitPos + offC, midCyan);
        }

        // High-frequency jagged electric plasma lightning arcs spiraling down the beam!
        const int arcSegs = 8;
        for (int strand = 0; strand < 2; strand++)
        {
            Vector3 prev = emitterPos;
            float phase = _animTime * (28f + strand * 11f) + strand * 3.1f;
            for (int s = 1; s <= arcSegs; s++)
            {
                float u = s / (float)arcSegs;
                float amp = MathF.Sin(u * Mathf.Pi) * (_heavyKerf ? 0.24f : 0.16f);
                float jA = MathF.Sin(phase + s * 2.7f) * amp;
                float jB = MathF.Cos(phase * 1.17f - s * 3.1f) * amp;
                Vector3 next = emitterPos.Lerp(hitPos, u) + sideA * jA + sideB * jB;
                _gizmo.AddLine(prev, next, strand == 0 ? hotWhite : outerCyan);
                prev = next;
            }
        }

        // Molten contact flare ring right on the cut surface
        float flareR = ActiveKerfRadiusMeters * (1.12f + 0.12f * MathF.Sin(_animTime * 42f));
        _gizmo.AddRing(hitPos, n, flareR, 18, moltenRim, 0.04f);
        _gizmo.AddRing(hitPos, n, flareR * 0.55f, 14, hotWhite, 0.06f);
    }

    private void DrawHoverReticle(Vector3 hitPos, Vector3 hitNormal)
    {
        Vector3 n = hitNormal.LengthSquared() > 1e-4f ? hitNormal.Normalized() : Vector3.Up;
        float pulse = 1.0f + 0.05f * MathF.Sin(_animTime * 6.5f);
        float r = ActiveKerfRadiusMeters * pulse;
        Color cyanOuter = new(0.12f, 0.92f, 1.0f, 0.92f);
        Color cyanInner = new(0.75f, 0.98f, 1.0f, 0.95f);

        Vector3 p = hitPos + n * 0.04f;
        _gizmo.AddRing(hitPos, n, r, 24, cyanOuter, 0.04f);
        _gizmo.AddRing(hitPos, n, r * 0.42f, 16, cyanInner, 0.045f);

        Vector3 t1 = n.Cross(MathF.Abs(n.Y) < 0.92f ? Vector3.Up : Vector3.Right).Normalized();
        Vector3 t2 = n.Cross(t1).Normalized();
        float arm = r * 1.55f;
        _gizmo.AddLine(p - t1 * arm, p + t1 * arm, cyanOuter);
        _gizmo.AddLine(p - t2 * arm * 0.55f, p + t2 * arm * 0.55f, cyanInner);
    }

    private void DrawLaserSliceGuide(Vector3 a, Vector3 b, Vector3 normal)
    {
        Vector3 n = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
        Color guideCore = new(0.88f, 0.99f, 1.0f, 0.96f);
        Color guideCyan = new(0.10f, 0.90f, 1.0f, 0.85f);
        Color guideGlow = new(0.08f, 0.72f, 1.0f, 0.45f);

        Vector3 off = n * 0.06f;
        _gizmo.AddLine(a + off, b + off, guideCore);
        _gizmo.AddLine(a + off + Vector3.Up * 0.06f, b + off + Vector3.Up * 0.06f, guideCyan);
        _gizmo.AddLine(a + off - Vector3.Up * 0.06f, b + off - Vector3.Up * 0.06f, guideGlow);

        // Anchor rings at start & end of slice plane
        _gizmo.AddRing(a, n, ActiveKerfRadiusMeters * 0.9f, 16, guideCyan, 0.06f);
        _gizmo.AddRing(b, n, ActiveKerfRadiusMeters * 0.9f, 16, guideCore, 0.06f);
    }

    private void SpawnSparksAt(Vector3 pos, Vector3 normal, VoxelMaterial mat, int count)
    {
        Vector3 n = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
        bool isSteel = mat is VoxelMaterial.StructuralSteel or VoxelMaterial.RebarSteel or VoxelMaterial.SheetMetal;
        bool isGlass = mat == VoxelMaterial.Glass;

        for (int i = 0; i < count; i++)
        {
            ref PlasmaSpark sp = ref _sparks[_sparkCursor];
            _sparkCursor = (_sparkCursor + 1) % SparkPoolSize;

            float rx = (float)(_rng.NextDouble() * 2.0 - 1.0);
            float ry = (float)(_rng.NextDouble() * 2.0 - 1.0);
            float rz = (float)(_rng.NextDouble() * 2.0 - 1.0);
            Vector3 spray = (n * 0.95f + new Vector3(rx, MathF.Abs(ry) * 0.85f + 0.15f, rz)).Normalized();
            float speed = (isSteel ? 7.5f : 5.2f) + (float)_rng.NextDouble() * (isSteel ? 7.5f : 4.8f);

            sp.Active = true;
            sp.Pos = pos + n * 0.05f;
            sp.Vel = spray * speed;
            sp.Age = 0f;
            sp.Lifetime = (isSteel ? 0.42f : 0.30f) + (float)_rng.NextDouble() * 0.32f;
            sp.Size = (isSteel ? 1.25f : 0.88f) + (float)_rng.NextDouble() * 0.55f;

            if (isGlass)
            {
                sp.HotColor = new Color(0.86f, 0.98f, 1.0f, 1.0f);
                sp.CoolColor = new Color(0.20f, 0.82f, 1.0f, 0.0f);
            }
            else if (i % 4 == 0)
            {
                // Electric plasma arc spark
                sp.HotColor = new Color(0.80f, 0.98f, 1.0f, 1.0f);
                sp.CoolColor = new Color(0.10f, 0.78f, 1.0f, 0.0f);
            }
            else
            {
                // White-hot molten metal/masonry spark cooling to bright orange-amber!
                sp.HotColor = new Color(1.0f, 0.95f, 0.72f, 1.0f);
                sp.CoolColor = new Color(1.0f, 0.34f, 0.04f, 0.0f);
            }
        }
    }

    private void SpawnMoltenBead(Vector3 pos, float jitterRadius)
    {
        ref MoltenBead b = ref _beads[_beadCursor];
        _beadCursor = (_beadCursor + 1) % MoltenBeadPoolSize;

        Vector3 jitter = new(
            (float)(_rng.NextDouble() * 2.0 - 1.0) * jitterRadius,
            (float)(_rng.NextDouble() * 2.0 - 1.0) * jitterRadius * 0.6f,
            (float)(_rng.NextDouble() * 2.0 - 1.0) * jitterRadius);

        b.Active = true;
        b.Pos = pos + jitter;
        b.Age = 0f;
        b.Lifetime = 1.85f + (float)_rng.NextDouble() * 0.85f;
        b.Scale = 0.85f + (float)_rng.NextDouble() * 0.55f;
    }

    private void UpdateSparksAndBeads(float dt)
    {
        // 1. Update high-velocity spark streaks with gravity + ground bounce
        int visSparks = 0;
        for (int i = 0; i < SparkPoolSize; i++)
        {
            ref PlasmaSpark sp = ref _sparks[i];
            if (!sp.Active) continue;

            sp.Age += dt;
            if (sp.Age >= sp.Lifetime)
            {
                sp.Active = false;
                continue;
            }

            sp.Vel.Y -= 16.5f * dt;
            sp.Vel *= MathF.Max(0.1f, 1.0f - 1.6f * dt);
            sp.Pos += sp.Vel * dt;
            if (sp.Pos.Y < 0.04f && sp.Vel.Y < 0f)
            {
                sp.Pos.Y = 0.04f;
                sp.Vel.Y = -sp.Vel.Y * 0.38f;
                sp.Vel.X *= 0.65f;
                sp.Vel.Z *= 0.65f;
            }

            float t = sp.Age / sp.Lifetime;
            Vector3 velDir = sp.Vel.LengthSquared() > 0.04f ? sp.Vel.Normalized() : Vector3.Up;
            Vector3 upRef = MathF.Abs(velDir.Dot(Vector3.Up)) > 0.92f ? Vector3.Right : Vector3.Up;
            float stretch = Mathf.Clamp(sp.Vel.Length() * 0.16f, 0.45f, 2.2f) * sp.Size * (1.0f - t * 0.45f);
            float thick = sp.Size * (1.0f - t * 0.55f);

            Basis b = Basis.LookingAt(velDir, upRef).Scaled(new Vector3(thick, thick, stretch));
            _sparkMultiMesh.SetInstanceTransform(visSparks, new Transform3D(b, sp.Pos));
            _sparkMultiMesh.SetInstanceColor(visSparks, sp.HotColor.Lerp(sp.CoolColor, t));
            visSparks++;
        }
        _sparkMultiMesh.VisibleInstanceCount = visSparks;

        // 2. Update cooling molten glow beads along freshly cut edges
        int visBeads = 0;
        for (int i = 0; i < MoltenBeadPoolSize; i++)
        {
            ref MoltenBead mb = ref _beads[i];
            if (!mb.Active) continue;

            mb.Age += dt;
            if (mb.Age >= mb.Lifetime)
            {
                mb.Active = false;
                continue;
            }

            float t = mb.Age / mb.Lifetime;
            float s = mb.Scale * (1.0f - t * 0.62f);
            Color c = t < 0.28f
                ? new Color(0.86f, 0.98f, 1.0f, 0.92f).Lerp(new Color(1.0f, 0.64f, 0.14f, 0.88f), t / 0.28f)
                : new Color(1.0f, 0.64f, 0.14f, 0.88f).Lerp(new Color(0.65f, 0.08f, 0.01f, 0.0f), (t - 0.28f) / 0.72f);

            _beadMultiMesh.SetInstanceTransform(visBeads, new Transform3D(Basis.Identity.Scaled(Vector3.One * s), mb.Pos));
            _beadMultiMesh.SetInstanceColor(visBeads, c);
            visBeads++;
        }
        _beadMultiMesh.VisibleInstanceCount = visBeads;
    }

    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
}
