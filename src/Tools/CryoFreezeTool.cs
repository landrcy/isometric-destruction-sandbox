using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool [C] Cryo Freeze Laser (hotkey C) — works just like Plasma Saw, but freezes everything it hits into
/// brittle crystalline CryoIce that shatters like glass!
/// - Left-click &amp; hold-drag: projects a glowing sub-zero Cryo Laser directly to your mouse cursor, freezing
///   walls, vehicles, steel, and burning timber along a continuous unbroken path (extinguishing fire instantly).
/// - Right-click drag &amp; release: straight Cryo Freeze Laser Line Sweep across structures (or quick RMB tap
///   to lob a Cryo Bomb splash).
/// - Press R: toggle Precision Beam (0.62m) vs. Wide Beam (1.25m).
/// </summary>
public partial class CryoFreezeTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.CryoFreeze;

    private const int CrystalPoolSize = 160;
    private const float FreezeTickIntervalSec = 0.032f;
    private const float LaserLineSweepSpeedMps = 13.5f;

    private sealed class ActiveCryoSweep
    {
        public Vector3 Start;
        public Vector3 End;
        public Vector3 SurfaceNormal;
        public float Radius;
        public float Progress;
        public float TotalLength;
    }

    private sealed class FlyingCryoBomb
    {
        public Vector3 Pos;
        public Vector3 Vel;
        public float Elapsed;
        public float MaxFlightSec;
        public MeshInstance3D MeshNode = null!;
        public OmniLight3D Light = null!;
    }

    private sealed class FrostDomeRing
    {
        public Vector3 Center;
        public float MaxRadius;
        public float Elapsed;
        public float Duration;
        public MeshInstance3D Dome = null!;
    }

    private struct FrostCrystal
    {
        public bool Active;
        public Vector3 Pos;
        public Vector3 Vel;
        public float Age;
        public float Lifetime;
        public float Size;
        public float Spin;
    }

    private Shader? _laserShader;
    private GizmoCanvas _gizmo = null!;
    private MeshInstance3D _emitterNode = null!;
    private MeshInstance3D _laserOuter = null!;
    private MeshInstance3D _laserCore = null!;
    private MeshInstance3D _contactFlare = null!;
    private OmniLight3D _rayLight = null!;
    private MultiMeshInstance3D _crystalInst = null!;
    private MultiMesh _crystalMultiMesh = null!;

    private readonly FrostCrystal[] _crystals = new FrostCrystal[CrystalPoolSize];
    private int _crystalCursor;
    private readonly List<ActiveCryoSweep> _sweeps = new(4);
    private readonly List<FlyingCryoBomb> _bombs = new(6);
    private readonly List<FrostDomeRing> _domes = new(6);
    private readonly Random _rng = new(5411);

    private bool _isActive;
    private bool _wideBeam;
    private bool _isRayHeld;
    private bool _isLineDragHeld;
    private Vector3 _lineDragStart;
    private Vector3 _lineDragEnd;
    private Vector3 _lineDragNormal = Vector3.Up;

    private Vector3 _lastFreezePos;
    private Vector3 _lastFreezeNormal = Vector3.Up;
    private bool _hasLastFreezePos;
    private Vector3 _currentBeamStart;
    private Vector3 _currentBeamHit;
    private Vector3 _currentBeamNormal = Vector3.Up;
    private bool _beamVisualActive;
    private float _beamHoldFade;
    private float _freezeTimer;
    private float _audioTimer;
    private float _animTime;

    private bool _scriptedBeamActive;
    private Vector3 _scriptedBeamOrigin;
    private Vector3 _scriptedBeamTarget;
    private Vector3 _scriptedBeamNormal = Vector3.Up;

    public bool IsWideBeam => _wideBeam;
    public float ActiveFreezeRadiusMeters => _wideBeam
        ? SuperWeaponMath.CryoWideRadiusMeters
        : SuperWeaponMath.CryoPrecisionRadiusMeters;

    public bool IsScriptedOverride => _scriptedBeamActive || _sweeps.Count > 0 || _bombs.Count > 0 || _domes.Count > 0;

    public override void _Ready()
    {
        Name = "CryoFreezeTool";
        _laserShader = ResourceLoader.Load<Shader>("res://assets/shaders/orbital_ion_beam.gdshader");
        _gizmo = new GizmoCanvas("CryoFreezeGizmo");
        AddChild(_gizmo.Instance);

        // 1. Hovering frosted metallic Cryo Laser emitter nozzle (mirrors Plasma Saw's sleek emitter!)
        var emitterMesh = new CylinderMesh
        {
            TopRadius = 0.14f,
            BottomRadius = 0.08f,
            Height = 0.28f,
            RadialSegments = 12
        };
        var emitterMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.16f, 0.24f, 0.34f),
            Metallic = 0.85f,
            Roughness = 0.24f,
            EmissionEnabled = true,
            Emission = new Color(0.12f, 0.78f, 1.0f),
            EmissionEnergyMultiplier = 2.2f
        };
        _emitterNode = new MeshInstance3D
        {
            Name = "CryoEmitterNozzle",
            Mesh = emitterMesh,
            MaterialOverride = emitterMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_emitterNode);

        // 1b. Volumetric procedural Cryo Freeze Laser beam (outer glacial sheath + razor-bright icy-white core)
        var beamCyl = new CylinderMesh
        {
            TopRadius = 1.0f,
            BottomRadius = 1.0f,
            Height = 1.0f,
            RadialSegments = 20,
            Rings = 4,
            CapTop = false,
            CapBottom = false
        };
        var outerLaserMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.06f, 0.62f, 0.98f, 0.56f),
            EmissionEnabled = true,
            Emission = new Color(0.10f, 0.78f, 1.0f),
            EmissionEnergyMultiplier = 2.6f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };
        _laserOuter = new MeshInstance3D
        {
            Name = "CryoLaserOuterBeam",
            Mesh = beamCyl,
            MaterialOverride = outerLaserMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        if (_laserShader != null)
        {
            var shOuter = new ShaderMaterial { Shader = _laserShader };
            shOuter.SetShaderParameter("core_color", new Color(0.68f, 0.96f, 1.0f));
            shOuter.SetShaderParameter("mid_color", new Color(0.08f, 0.74f, 1.0f));
            shOuter.SetShaderParameter("outer_color", new Color(0.04f, 0.34f, 0.92f));
            shOuter.SetShaderParameter("intensity", 3.4f);
            shOuter.SetShaderParameter("edge_power", 2.2f);
            shOuter.SetShaderParameter("scroll_speed", 8.5f);
            shOuter.SetShaderParameter("streak_density", 10.0f);
            shOuter.SetShaderParameter("opacity_scale", 0.92f);
            _laserOuter.MaterialOverride = shOuter;
        }
        AddChild(_laserOuter);

        var coreLaserMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.88f, 0.98f, 1.0f),
            EmissionEnabled = true,
            Emission = new Color(0.75f, 0.97f, 1.0f),
            EmissionEnergyMultiplier = 3.8f
        };
        _laserCore = new MeshInstance3D
        {
            Name = "CryoLaserCoreBeam",
            Mesh = beamCyl,
            MaterialOverride = coreLaserMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_laserCore);

        // 2. Soft crystalline contact flare right where the Cryo Laser strikes the surface
        var flareMesh = new SphereMesh { Radius = 0.34f, Height = 0.68f, RadialSegments = 14, Rings = 8 };
        var flareMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.68f, 0.96f, 1.0f, 0.72f),
            EmissionEnabled = true,
            Emission = new Color(0.58f, 0.95f, 1.0f),
            EmissionEnergyMultiplier = 3.4f
        };
        _contactFlare = new MeshInstance3D
        {
            Name = "CryoContactFlare",
            Mesh = flareMesh,
            MaterialOverride = flareMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_contactFlare);

        // 3. Glacial cyan-white point light illuminating the frozen contact zone
        _rayLight = new OmniLight3D
        {
            LightColor = new Color(0.50f, 0.94f, 1.0f),
            OmniRange = 8.5f,
            OmniAttenuation = 1.55f,
            LightEnergy = 4.2f,
            ShadowEnabled = false,
            Visible = false
        };
        AddChild(_rayLight);

        // 4. Pooled swirling frost crystals & cryo mist motes
        var crystalMesh = new BoxMesh { Size = new Vector3(0.085f, 0.085f, 0.085f) };
        var crystalMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add
        };
        _crystalMultiMesh = new MultiMesh();
        _crystalMultiMesh.TransformFormat = MultiMesh.TransformFormatEnum.Transform3D;
        _crystalMultiMesh.UseColors = true;
        _crystalMultiMesh.Mesh = crystalMesh;
        _crystalMultiMesh.InstanceCount = CrystalPoolSize;
        _crystalMultiMesh.VisibleInstanceCount = 0;

        _crystalInst = new MultiMeshInstance3D
        {
            Name = "CryoFrostCrystals",
            Multimesh = _crystalMultiMesh,
            MaterialOverride = crystalMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_crystalInst);
    }

    public void SetWideBeam(bool wide, bool showToast = false)
    {
        if (_wideBeam == wide) return;
        _wideBeam = wide;
        if (showToast)
        {
            SandboxServices.Instance?.NotifyStatusToast(_wideBeam
                ? "Cryo Freeze Laser: Wide Beam (1.25m)"
                : "Cryo Freeze Laser: Precision Beam (0.62m)");
        }
    }

    public void OnActivated()
    {
        _isActive = true;
        _isRayHeld = false;
        _isLineDragHeld = false;
        _hasLastFreezePos = false;
        _beamVisualActive = false;
        _freezeTimer = 0f;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _isRayHeld = false;
        _isLineDragHeld = false;
        _hasLastFreezePos = false;
        _beamVisualActive = false;
        HideBeamNodes();
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _isRayHeld = false;
        _isLineDragHeld = false;
        _scriptedBeamActive = false;
        _hasLastFreezePos = false;
        _beamVisualActive = false;
        _beamHoldFade = 0f;
        _sweeps.Clear();
        HideBeamNodes();
        _gizmo.Clear();
        ClearAllCryo();
    }

    private void HideBeamNodes()
    {
        if (_emitterNode != null) _emitterNode.Visible = false;
        if (_laserOuter != null) _laserOuter.Visible = false;
        if (_laserCore != null) _laserCore.Visible = false;
        if (_contactFlare != null) _contactFlare.Visible = false;
        if (_rayLight != null) _rayLight.Visible = false;
    }

    public void ClearAllCryo()
    {
        _sweeps.Clear();
        for (int i = 0; i < _bombs.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_bombs[i].MeshNode)) _bombs[i].MeshNode.QueueFree();
            if (GodotObject.IsInstanceValid(_bombs[i].Light)) _bombs[i].Light.QueueFree();
        }
        _bombs.Clear();

        for (int i = 0; i < _domes.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_domes[i].Dome)) _domes[i].Dome.QueueFree();
        }
        _domes.Clear();

        for (int i = 0; i < CrystalPoolSize; i++) _crystals[i].Active = false;
        if (_crystalMultiMesh != null) _crystalMultiMesh.VisibleInstanceCount = 0;
    }

    public void SetScriptedFreezeBeam(Vector3 origin, Vector3 target, bool wideBeam = true)
    {
        _wideBeam = wideBeam;
        _scriptedBeamActive = true;
        _scriptedBeamOrigin = origin;
        _scriptedBeamTarget = target;
        _scriptedBeamNormal = (origin - target).LengthSquared() > 1e-4f
            ? (origin - target).Normalized()
            : Vector3.Up;
    }

    public void StopScriptedFreezeBeam()
    {
        _scriptedBeamActive = false;
        _beamVisualActive = false;
        _hasLastFreezePos = false;
        HideBeamNodes();
    }

    public void StartCryoLineSweep(Vector3 startPos, Vector3 endPos, Vector3 normal, float radiusMeters)
    {
        float len = startPos.DistanceTo(endPos);
        if (len < 0.1f) return;
        _sweeps.Add(new ActiveCryoSweep
        {
            Start = startPos,
            End = endPos,
            SurfaceNormal = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up,
            Radius = MathF.Max(0.45f, radiusMeters),
            Progress = 0f,
            TotalLength = len
        });
        SandboxServices.Instance?.Audio?.PlayUiClick(1.38f);
    }

    public void ThrowCryoBomb(Vector3 origin, Vector3 target)
    {
        NumVec3 velNum = SuperWeaponMath.SolveCryoBombThrow(
            new NumVec3(origin.X, origin.Y, origin.Z),
            new NumVec3(target.X, target.Y, target.Z),
            out float flightSec);

        var canister = new CylinderMesh
        {
            TopRadius = 0.14f,
            BottomRadius = 0.14f,
            Height = 0.44f,
            RadialSegments = 12
        };
        var mat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.55f, 0.90f, 1.0f),
            Metallic = 0.55f,
            Roughness = 0.18f,
            EmissionEnabled = true,
            Emission = new Color(0.32f, 0.88f, 1.0f),
            EmissionEnergyMultiplier = 2.4f
        };
        var node = new MeshInstance3D
        {
            Mesh = canister,
            MaterialOverride = mat,
            Position = origin
        };
        AddChild(node);

        var light = new OmniLight3D
        {
            LightColor = new Color(0.45f, 0.92f, 1.0f),
            OmniRange = 5.5f,
            LightEnergy = 2.6f,
            ShadowEnabled = false,
            Position = origin
        };
        AddChild(light);

        _bombs.Add(new FlyingCryoBomb
        {
            Pos = origin,
            Vel = new Vector3(velNum.X, velNum.Y, velNum.Z),
            Elapsed = 0f,
            MaxFlightSec = flightSec + 0.04f,
            MeshNode = node,
            Light = light
        });

        SandboxServices.Instance?.Audio?.PlayUiClick(1.25f);
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
            if (key.Keycode == Key.R)
            {
                SetWideBeam(!_wideBeam, showToast: true);
                SandboxServices.Instance?.Audio?.PlayUiClick(_wideBeam ? 0.95f : 1.20f);
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed && !pointerOverUi)
                {
                    _isRayHeld = true;
                    _hasLastFreezePos = false;
                    _freezeTimer = 0f;
                    GetViewport().SetInputAsHandled();
                }
                else if (!mb.Pressed)
                {
                    _isRayHeld = false;
                    _hasLastFreezePos = false;
                    _beamVisualActive = false;
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                if (mb.Pressed && !pointerOverUi)
                {
                    if (TryAimCryoTarget(camera, mb.Position, out Vector3 hitPos, out Vector3 hitNorm, out _))
                    {
                        _isLineDragHeld = true;
                        _lineDragStart = hitPos;
                        _lineDragEnd = hitPos;
                        _lineDragNormal = hitNorm;
                        GetViewport().SetInputAsHandled();
                    }
                }
                else if (!mb.Pressed && _isLineDragHeld)
                {
                    _isLineDragHeld = false;
                    float dist = _lineDragStart.DistanceTo(_lineDragEnd);
                    if (dist >= 0.55f)
                    {
                        StartCryoLineSweep(_lineDragStart, _lineDragEnd, _lineDragNormal, ActiveFreezeRadiusMeters * 1.15f);
                    }
                    else
                    {
                        Vector3 origin = camera.GlobalPosition + (-camera.GlobalBasis.Z) * 3.0f + Vector3.Down * 1.2f;
                        ThrowCryoBomb(origin, _lineDragStart);
                    }
                    GetViewport().SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive && !_scriptedBeamActive && _sweeps.Count == 0)
        {
            HideBeamNodes();
            _gizmo.Clear();
            return;
        }

        _gizmo.Clear();
        bool suppressHover = SandboxServices.Instance?.SuppressToolHoverPreviews ?? false;

        if (_isLineDragHeld)
        {
            Vector2 mouse = GetViewport().GetMousePosition();
            if (TryAimCryoTarget(camera, mouse, out Vector3 endPos, out _, out _))
                _lineDragEnd = endPos;

            Color guideCol = new(0.42f, 0.94f, 1.0f, 0.92f);
            _gizmo.AddLine(_lineDragStart + Vector3.Up * 0.08f, _lineDragEnd + Vector3.Up * 0.08f, guideCol);
            _gizmo.AddRing(_lineDragStart, Vector3.Up, ActiveFreezeRadiusMeters, 20, guideCol, 0.08f);
            _gizmo.AddRing(_lineDragEnd, Vector3.Up, ActiveFreezeRadiusMeters, 20, guideCol, 0.08f);
        }
        else if (_isActive && !suppressHover && !pointerOverUi && !_isRayHeld && _sweeps.Count == 0)
        {
            Vector2 mouse = GetViewport().GetMousePosition();
            if (TryAimCryoTarget(camera, mouse, out Vector3 hitPos, out Vector3 hitNorm, out _))
            {
                Color frostCyan = new(0.48f, 0.94f, 1.0f, 0.88f);
                _gizmo.AddRing(hitPos, hitNorm, ActiveFreezeRadiusMeters, 24, frostCyan, 0.05f);
                _gizmo.AddRing(hitPos, hitNorm, ActiveFreezeRadiusMeters * 0.42f, 16, new Color(0.88f, 0.99f, 1.0f, 0.92f), 0.06f);
            }
        }

        if (_beamVisualActive)
        {
            _beamHoldFade = 1.0f;
            RenderActiveCryoLaser(_currentBeamStart, _currentBeamHit, _currentBeamNormal, 1.0f);
        }
        else if (_beamHoldFade > 0.01f)
        {
            _beamHoldFade = Mathf.Max(0f, _beamHoldFade - dt * 7.5f);
            RenderActiveCryoLaser(_currentBeamStart, _currentBeamHit, _currentBeamNormal, _beamHoldFade);
        }
        else
        {
            HideBeamNodes();
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (_freezeTimer > 0f) _freezeTimer = MathF.Max(0f, _freezeTimer - dt);
        if (_audioTimer > 0f) _audioTimer = MathF.Max(0f, _audioTimer - dt);

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            _beamVisualActive = false;
            return;
        }

        if (_scriptedBeamActive)
        {
            ExecuteFreezeLaserStep(_scriptedBeamOrigin, _scriptedBeamTarget, _scriptedBeamNormal);
            return;
        }

        if (!_isActive || !_isRayHeld)
        {
            if (_sweeps.Count == 0)
                _beamVisualActive = false;
            return;
        }

        Vector2 mouse = GetViewport().GetMousePosition();
        if (!TryAimCryoTarget(camera, mouse, out Vector3 hitPos, out Vector3 hitNorm, out Vector3 rayDir))
        {
            _beamVisualActive = false;
            return;
        }

        Vector3 emitterPos = ComputeEmitterOrigin(hitPos, hitNorm, rayDir);

        if (_freezeTimer > 0f && _hasLastFreezePos && hitPos.DistanceTo(_lastFreezePos) < PlasmaSawMath.MinDragSampleSpacingMeters)
        {
            _currentBeamStart = emitterPos;
            _currentBeamHit = hitPos;
            _currentBeamNormal = hitNorm;
            _beamVisualActive = true;
            return;
        }

        if (_hasLastFreezePos && hitPos.DistanceTo(_lastFreezePos) >= PlasmaSawMath.MinDragSampleSpacingMeters)
        {
            int steps = PlasmaSawMath.ComputeSweepSteps(ToNum(_lastFreezePos), ToNum(hitPos));
            for (int s = 1; s <= steps; s++)
            {
                float u = s / (float)steps;
                Vector3 samplePos = _lastFreezePos.Lerp(hitPos, u);
                Vector3 sampleNorm = _lastFreezeNormal.Lerp(hitNorm, u).Normalized();
                ExecuteFreezeLaserStep(emitterPos, samplePos, sampleNorm);
            }
        }
        else
        {
            ExecuteFreezeLaserStep(emitterPos, hitPos, hitNorm);
        }

        _lastFreezePos = hitPos;
        _lastFreezeNormal = hitNorm;
        _hasLastFreezePos = true;
        _freezeTimer = FreezeTickIntervalSec;
    }

    /// <summary>Called every frame by ToolController so sweeps, flying Cryo Bombs, and frost domes finish cleanly.</summary>
    public void TickActiveCryo(float dt)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        _animTime += dt;

        if (_scriptedBeamActive && !_isActive)
        {
            ExecuteFreezeLaserStep(_scriptedBeamOrigin, _scriptedBeamTarget, _scriptedBeamNormal);
            _gizmo.Clear();
            RenderActiveCryoLaser(_currentBeamStart, _currentBeamHit, _currentBeamNormal, 1.0f);
        }

        // Tick straight Cryo Laser sweeps
        for (int i = _sweeps.Count - 1; i >= 0; i--)
        {
            ActiveCryoSweep sw = _sweeps[i];
            float prev = sw.Progress;
            float next = MathF.Min(sw.TotalLength, sw.Progress + LaserLineSweepSpeedMps * dt);
            sw.Progress = next;

            int sub = Math.Clamp((int)MathF.Ceiling((next - prev) / 0.20f), 1, 10);
            Vector3 lastPt = sw.Start.Lerp(sw.End, next / MathF.Max(0.01f, sw.TotalLength));
            for (int s = 1; s <= sub; s++)
            {
                float d = Mathf.Lerp(prev, next, s / (float)sub);
                Vector3 pt = sw.Start.Lerp(sw.End, d / MathF.Max(0.01f, sw.TotalLength));
                if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine ve)
                    ve.ApplyCryoFreeze(pt, sw.Radius, out _);
                SpawnFrostCrystal(pt + sw.SurfaceNormal * 0.08f, sw.SurfaceNormal * RandRange(1.5f, 4.2f) + RandomSpread(1.4f), RandRange(0.75f, 1.35f));
            }

            _currentBeamHit = lastPt;
            _currentBeamNormal = sw.SurfaceNormal;
            _currentBeamStart = lastPt + sw.SurfaceNormal * 2.2f + Vector3.Up * 2.4f;
            _beamVisualActive = true;

            if (sw.Progress >= sw.TotalLength)
            {
                _sweeps.RemoveAt(i);
                if (_sweeps.Count == 0 && !_isRayHeld && !_scriptedBeamActive)
                    _beamVisualActive = false;
            }
        }

        // Tick flying Cryo Bombs (quick RMB tap)
        for (int i = _bombs.Count - 1; i >= 0; i--)
        {
            FlyingCryoBomb b = _bombs[i];
            b.Elapsed += dt;
            b.Vel.Y -= SuperWeaponMath.CryoGravityMps2 * dt;
            Vector3 nextPos = b.Pos + b.Vel * dt;

            if (_rng.NextDouble() < 0.85)
                SpawnFrostCrystal(b.Pos, -b.Vel * 0.12f + Vector3.Up * 0.5f, 0.7f);

            bool hit = nextPos.Y <= 0.15f || b.Elapsed >= b.MaxFlightSec;
            if (!hit && SandboxServices.Instance?.Structural is IVoxelSandboxEngine ve && ve.IsStaticVoxelSolidAt(nextPos))
                hit = true;

            b.Pos = nextPos;
            if (GodotObject.IsInstanceValid(b.MeshNode))
            {
                b.MeshNode.GlobalPosition = b.Pos;
                b.MeshNode.RotateX(7.5f * dt);
                b.MeshNode.RotateZ(5.2f * dt);
            }
            if (GodotObject.IsInstanceValid(b.Light))
                b.Light.GlobalPosition = b.Pos;

            if (hit)
            {
                DetonateCryoBomb(new Vector3(b.Pos.X, MathF.Max(0.25f, b.Pos.Y), b.Pos.Z));
                if (GodotObject.IsInstanceValid(b.MeshNode)) b.MeshNode.QueueFree();
                if (GodotObject.IsInstanceValid(b.Light)) b.Light.QueueFree();
                _bombs.RemoveAt(i);
            }
        }

        // Tick expanding frost domes
        for (int i = _domes.Count - 1; i >= 0; i--)
        {
            FrostDomeRing d = _domes[i];
            d.Elapsed += dt;
            float u = d.Elapsed / d.Duration;
            if (u >= 1.0f)
            {
                if (GodotObject.IsInstanceValid(d.Dome)) d.Dome.QueueFree();
                _domes.RemoveAt(i);
                continue;
            }
            float ease = 1.0f - MathF.Pow(1.0f - u, 3.0f);
            float rad = MathF.Max(0.25f, d.MaxRadius * ease);
            if (GodotObject.IsInstanceValid(d.Dome))
            {
                d.Dome.Scale = new Vector3(rad, rad, rad);
                if (d.Dome.MaterialOverride is StandardMaterial3D mat)
                    mat.AlbedoColor = new Color(0.62f, 0.94f, 1.0f, 0.42f * (1.0f - u));
            }
        }

        UpdateCrystals(dt);
    }

    private void ExecuteFreezeLaserStep(Vector3 emitterPos, Vector3 hitPos, Vector3 hitNormal)
    {
        _currentBeamStart = emitterPos;
        _currentBeamHit = hitPos;
        _currentBeamNormal = hitNormal;
        _beamVisualActive = true;

        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine ve)
        {
            int frozen = ve.ApplyCryoFreeze(hitPos, ActiveFreezeRadiusMeters, out _);
            if (frozen > 0 && _audioTimer <= 0f)
            {
                _audioTimer = 0.09f;
                SandboxServices.Instance?.Audio?.PlayImpact(
                    new ImpactAudioEvent("glass", new NumVec3(hitPos.X, hitPos.Y, hitPos.Z), 32f, false));
            }
        }

        for (int k = 0; k < 4; k++)
        {
            Vector3 spray = hitNormal * RandRange(1.4f, 4.6f) + RandomSpread(2.1f);
            SpawnFrostCrystal(hitPos + hitNormal * 0.06f, spray, RandRange(0.70f, 1.45f));
        }
    }

    private void RenderActiveCryoLaser(Vector3 emitterPos, Vector3 hitPos, Vector3 surfaceNormal, float intensity)
    {
        Vector3 n = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        Vector3 dir = hitPos - emitterPos;
        float len = dir.Length();
        if (len < 0.05f) return;
        Vector3 dirN = dir / len;

        // 1. Hovering frosted metallic emitter nozzle aimed directly at the cursor hit point
        _emitterNode.Visible = true;
        _emitterNode.GlobalPosition = emitterPos;
        Vector3 upRef = MathF.Abs(dirN.Dot(Vector3.Up)) > 0.94f ? Vector3.Right : Vector3.Up;
        Basis aimBasis = Basis.LookingAt(dirN, upRef);
        Basis cylAim = aimBasis * new Basis(Vector3.Right, Mathf.Pi * 0.5f);
        _emitterNode.GlobalBasis = cylAim;

        // 1b. Volumetric procedural Cryo Freeze Laser beam straight from emitter to mouse hit point!
        Vector3 beamMid = (emitterPos + hitPos) * 0.5f;
        float rOuterBeam = (_wideBeam ? 0.25f : 0.16f) * (0.94f + 0.08f * MathF.Sin(_animTime * 42f)) * intensity;
        float rCoreBeam = (_wideBeam ? 0.075f : 0.048f) * intensity;
        _laserOuter.Visible = true;
        _laserOuter.GlobalTransform = new Transform3D(cylAim.ScaledLocal(new Vector3(rOuterBeam, len, rOuterBeam)), beamMid);
        _laserCore.Visible = true;
        _laserCore.GlobalTransform = new Transform3D(cylAim.ScaledLocal(new Vector3(rCoreBeam, len, rCoreBeam)), beamMid);

        // 2. Pulsing crystalline contact flare right on the surface being frozen
        float flareScale = (_wideBeam ? 1.25f : 0.85f) * (0.90f + 0.14f * MathF.Sin(_animTime * 38f)) * intensity;
        _contactFlare.Visible = true;
        _contactFlare.GlobalPosition = hitPos + n * 0.08f;
        _contactFlare.Scale = Vector3.One * MathF.Max(0.05f, flareScale);

        // 3. Glacial cyan point light at the freeze spot
        _rayLight.Visible = true;
        _rayLight.GlobalPosition = hitPos + n * 0.28f;
        _rayLight.LightEnergy = 4.4f * intensity * (0.88f + 0.20f * MathF.Sin(_animTime * 44f));

        // 4. Razor-sharp Plasma-Saw-style Cryo Laser beam + crackling glacial frost helices via GizmoCanvas!
        Color outerIce = new(0.18f, 0.78f, 1.0f, 0.78f * intensity);
        Color midFrost = new(0.58f, 0.94f, 1.0f, 0.94f * intensity);
        Color pureWhite = new(0.96f, 0.99f, 1.0f, 0.99f * intensity);

        Vector3 sideA = dirN.Cross(upRef).Normalized();
        Vector3 sideB = dirN.Cross(sideA).Normalized();
        float rOuter = (_wideBeam ? 0.135f : 0.080f) * intensity;
        float rCore = rOuter * 0.42f;

        // Blinding ice-white center beam + 6-strand volumetric glacial-cyan laser sheath
        _gizmo.AddLine(emitterPos, hitPos, pureWhite);
        for (int k = 0; k < 6; k++)
        {
            float ang = (k / 6.0f) * Mathf.Tau + _animTime * 11f;
            Vector3 offO = (sideA * MathF.Cos(ang) + sideB * MathF.Sin(ang)) * rOuter;
            Vector3 offC = (sideA * MathF.Cos(ang) + sideB * MathF.Sin(ang)) * rCore;
            _gizmo.AddLine(emitterPos + offO * 0.45f, hitPos + offO, outerIce);
            _gizmo.AddLine(emitterPos + offC * 0.55f, hitPos + offC, midFrost);
        }

        // Twin crackling sub-zero frost-energy arcs spiraling down the laser
        const int arcSegs = 9;
        for (int strand = 0; strand < 2; strand++)
        {
            Vector3 prev = emitterPos;
            float phase = _animTime * (24f + strand * 9f) + strand * 3.14f;
            for (int s = 1; s <= arcSegs; s++)
            {
                float u = s / (float)arcSegs;
                float amp = MathF.Sin(u * Mathf.Pi) * (_wideBeam ? 0.24f : 0.15f);
                float jA = MathF.Sin(phase + s * 2.5f) * amp;
                float jB = MathF.Cos(phase * 1.15f - s * 2.9f) * amp;
                Vector3 next = emitterPos.Lerp(hitPos, u) + sideA * jA + sideB * jB;
                _gizmo.AddLine(prev, next, strand == 0 ? pureWhite : midFrost);
                prev = next;
            }
        }

        // Crystalline contact freeze rings hugging the target surface
        float ringR = ActiveFreezeRadiusMeters * (0.94f + 0.10f * MathF.Sin(_animTime * 34f));
        _gizmo.AddRing(hitPos, n, ringR, 22, outerIce, 0.05f);
        _gizmo.AddRing(hitPos, n, ringR * 0.52f, 16, pureWhite, 0.07f);
    }

    private void DetonateCryoBomb(Vector3 center)
    {
        float rad = SuperWeaponMath.CryoBombRadiusMeters;
        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine ve)
            ve.ApplyCryoFreeze(center, rad, out _);

        SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent("glass", new NumVec3(center.X, center.Y, center.Z), 95f, true));
        SandboxServices.Instance?.Camera?.AddTrauma(0.24f);

        for (int i = 0; i < 32; i++)
        {
            Vector3 dir = new Vector3(RandRange(-1f, 1f), RandRange(0.1f, 1.1f), RandRange(-1f, 1f)).Normalized();
            SpawnFrostCrystal(center + dir * RandRange(0.2f, 1.2f), dir * RandRange(3.2f, 8.8f), RandRange(0.9f, 1.7f));
        }

        var sphere = new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 20, Rings = 12 };
        var mat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.62f, 0.94f, 1.0f, 0.42f),
            EmissionEnabled = true,
            Emission = new Color(0.55f, 0.95f, 1.0f),
            EmissionEnergyMultiplier = 2.4f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };
        var domeNode = new MeshInstance3D
        {
            Mesh = sphere,
            MaterialOverride = mat,
            Position = center,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(domeNode);

        _domes.Add(new FrostDomeRing
        {
            Center = center,
            MaxRadius = rad * 1.10f,
            Elapsed = 0f,
            Duration = 0.62f,
            Dome = domeNode
        });
    }

    private static Vector3 ComputeEmitterOrigin(Vector3 hitPos, Vector3 hitNormal, Vector3 rayDir)
    {
        Vector3 backDir = (-rayDir + hitNormal * 0.45f + Vector3.Up * 0.55f);
        backDir = backDir.LengthSquared() > 1e-4f ? backDir.Normalized() : Vector3.Up;
        return hitPos + backDir * 3.2f;
    }

    private void SpawnFrostCrystal(Vector3 pos, Vector3 vel, float size)
    {
        ref FrostCrystal c = ref _crystals[_crystalCursor];
        _crystalCursor = (_crystalCursor + 1) % CrystalPoolSize;
        c.Active = true;
        c.Pos = pos;
        c.Vel = vel;
        c.Age = 0f;
        c.Lifetime = RandRange(0.28f, 0.72f);
        c.Size = size;
        c.Spin = RandRange(-6f, 6f);
    }

    private void UpdateCrystals(float dt)
    {
        int cap = _crystalMultiMesh.InstanceCount;
        int visible = 0;
        for (int i = 0; i < CrystalPoolSize && visible < cap; i++)
        {
            ref FrostCrystal c = ref _crystals[i];
            if (!c.Active) continue;
            c.Age += dt;
            if (c.Age >= c.Lifetime)
            {
                c.Active = false;
                continue;
            }
            c.Vel *= (1.0f - MathF.Min(0.9f, dt * 1.6f));
            c.Vel.Y -= 2.2f * dt;
            c.Pos += c.Vel * dt;
            float fade = 1.0f - (c.Age / c.Lifetime);
            Basis b = Basis.FromEuler(new Vector3(c.Age * c.Spin, c.Age * c.Spin * 0.7f, 0f)).Scaled(Vector3.One * MathF.Max(0.02f, c.Size * fade));
            _crystalMultiMesh.SetInstanceTransform(visible, new Transform3D(b, c.Pos));
            _crystalMultiMesh.SetInstanceColor(visible, new Color(0.72f, 0.96f, 1.0f, fade * 0.92f));
            visible++;
        }
        _crystalMultiMesh.VisibleInstanceCount = visible;
    }

    private static bool TryAimCryoTarget(Camera3D camera, Vector2 screenPos, out Vector3 hitPos, out Vector3 hitNormal, out Vector3 rayDir)
    {
        rayDir = camera.ProjectRayNormal(screenPos);
        if (ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out hitPos, out hitNormal, out _))
            return true;
        hitNormal = Vector3.Up;
        return false;
    }

    private Vector3 RandomSpread(float mag) => new(RandRange(-mag, mag), RandRange(-mag * 0.4f, mag), RandRange(-mag, mag));
    private float RandRange(float min, float max) => min + (float)_rng.NextDouble() * (max - min);
    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
}
