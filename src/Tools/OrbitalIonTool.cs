using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool [I] Orbital Ion Cannon (hotkey I):
/// - Left-click: locks an orbital satellite reticle onto the target (0.78s spin-up charge + vertical
///   laser sight-line + converging plasma sparks), then unleashes a procedural multi-shell volumetric
///   sky-to-ground energy beam (orbital_ion_beam.gdshader: soft Fresnel feathered edges, high-speed
///   downward streaming plasma filaments, spiraling electric lightning arcs, blazing ground flare, and
///   dual shockwave rings) that vaporizes EVERY material (including Structural Steel &amp; Concrete) down to ground.
/// - Right-click hold &amp; drag: sweeps an active Orbital Ion beam across structures!
/// </summary>
public partial class OrbitalIonTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.OrbitalIon;

    private const int SparkPoolSize = 160;
    private const string IonBeamShaderPath = "res://assets/shaders/orbital_ion_beam.gdshader";

    private sealed class ActiveIonStrike
    {
        public Vector3 GroundPos;
        public Vector3 SweepTargetPos;
        public bool HasSweep;
        public float ElapsedSec;
        public float FireTickAccum;
        public bool InitialBoomPlayed;
        public MeshInstance3D CoronaShell = null!;
        public MeshInstance3D PlasmaShell = null!;
        public MeshInstance3D CoreShell = null!;
        public MeshInstance3D GroundFlare = null!;
        public MeshInstance3D ShockRingA = null!;
        public MeshInstance3D ShockRingB = null!;
        public OmniLight3D Light = null!;
    }

    private struct IonSpark
    {
        public bool Active;
        public Vector3 Pos;
        public Vector3 Vel;
        public float Age;
        public float Lifetime;
        public float Size;
        public Color Color;
    }

    private Shader? _ionBeamShader;
    private GizmoCanvas _gizmo = null!;
    private MultiMeshInstance3D _sparkInst = null!;
    private MultiMesh _sparkMultiMesh = null!;
    private readonly IonSpark[] _sparks = new IonSpark[SparkPoolSize];
    private int _sparkCursor;
    private readonly List<ActiveIonStrike> _strikes = new(4);
    private readonly Random _rng = new(9103);

    private bool _isActive;
    private bool _isSweepHeld;
    private ActiveIonStrike? _heldSweepStrike;
    private float _animTime;
    private bool _scriptedOverride;

    public bool IsScriptedOverride => _scriptedOverride || _strikes.Count > 0;
    public int ActiveStrikeCount => _strikes.Count;

    public override void _Ready()
    {
        Name = "OrbitalIonTool";
        _ionBeamShader = ResourceLoader.Load<Shader>(IonBeamShaderPath);
        _gizmo = new GizmoCanvas("OrbitalIonGizmo");
        AddChild(_gizmo.Instance);

        var sparkMesh = new BoxMesh { Size = new Vector3(0.08f, 0.08f, 0.42f) };
        var sparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add
        };
        _sparkMultiMesh = new MultiMesh();
        _sparkMultiMesh.TransformFormat = MultiMesh.TransformFormatEnum.Transform3D;
        _sparkMultiMesh.UseColors = true;
        _sparkMultiMesh.Mesh = sparkMesh;
        _sparkMultiMesh.InstanceCount = SparkPoolSize;
        _sparkMultiMesh.VisibleInstanceCount = 0;

        _sparkInst = new MultiMeshInstance3D
        {
            Name = "OrbitalIonSparks",
            Multimesh = _sparkMultiMesh,
            MaterialOverride = sparkMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_sparkInst);
    }

    public void OnActivated()
    {
        _isActive = true;
        _isSweepHeld = false;
        _heldSweepStrike = null;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _isSweepHeld = false;
        _heldSweepStrike = null;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _isSweepHeld = false;
        _heldSweepStrike = null;
        _scriptedOverride = false;
        _gizmo.Clear();
        ClearAllStrikes();
    }

    public void ClearAllStrikes()
    {
        for (int i = 0; i < _strikes.Count; i++)
            CleanupStrikeNodes(_strikes[i]);
        _strikes.Clear();
        for (int i = 0; i < SparkPoolSize; i++) _sparks[i].Active = false;
        if (_sparkMultiMesh != null) _sparkMultiMesh.VisibleInstanceCount = 0;
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left && mb.Pressed && !pointerOverUi)
            {
                if (TryResolveGroundTarget(camera, mb.Position, out Vector3 groundPos))
                {
                    SpawnStrike(groundPos, null);
                    GetViewport().SetInputAsHandled();
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                if (mb.Pressed && !pointerOverUi)
                {
                    if (TryResolveGroundTarget(camera, mb.Position, out Vector3 groundPos))
                    {
                        _isSweepHeld = true;
                        _heldSweepStrike = SpawnStrike(groundPos, groundPos);
                        GetViewport().SetInputAsHandled();
                    }
                }
                else if (!mb.Pressed && _isSweepHeld)
                {
                    _isSweepHeld = false;
                    _heldSweepStrike = null;
                }
            }
        }
    }

    /// <summary>Programmatic trigger used by automated showcases &amp; tests.</summary>
    public void TriggerOrbitalStrikeAt(Vector3 startGroundPos, Vector3? sweepEndPos = null)
    {
        _scriptedOverride = true;
        SpawnStrike(new Vector3(startGroundPos.X, 0f, startGroundPos.Z),
            sweepEndPos.HasValue ? new Vector3(sweepEndPos.Value.X, 0f, sweepEndPos.Value.Z) : null);
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (!pointerOverUi && !(SandboxServices.Instance?.SuppressToolHoverPreviews ?? false))
        {
            Vector2 mouse = GetViewport().GetMousePosition();
            if (TryResolveGroundTarget(camera, mouse, out Vector3 hoverPos))
            {
                float r = SuperWeaponMath.IonDefaultCoreRadiusMeters;
                float pulse = 0.85f + 0.15f * MathF.Sin(_animTime * 6.5f);
                var cyan = new Color(0.24f, 0.90f, 1.0f, 0.88f);
                var inner = new Color(0.75f, 0.96f, 1.0f, 0.95f);
                _gizmo.AddRing(hoverPos, Vector3.Up, r, 32, cyan, 0.08f);
                _gizmo.AddRing(hoverPos, Vector3.Up, r * 0.45f * pulse, 20, inner, 0.09f);
                _gizmo.AddLine(hoverPos + Vector3.Up * 0.1f, hoverPos + Vector3.Up * 18f, new Color(0.35f, 0.92f, 1.0f, 0.48f));

                if (_isSweepHeld && _heldSweepStrike != null && _strikes.Contains(_heldSweepStrike))
                {
                    _heldSweepStrike.HasSweep = true;
                    _heldSweepStrike.SweepTargetPos = hoverPos;
                }
            }
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
    }

    /// <summary>Called every frame by ToolController so active orbital strikes finish cleanly regardless of active tool.</summary>
    public void TickActiveStrikes(float dt)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        _animTime += dt;
        _gizmo.Clear();
        float totalDur = SuperWeaponMath.IonChargeDurationSec + SuperWeaponMath.IonFireDurationSec;

        for (int i = _strikes.Count - 1; i >= 0; i--)
        {
            ActiveIonStrike s = _strikes[i];
            s.ElapsedSec += dt;
            float halfH = SuperWeaponMath.IonBeamSkyHeightMeters * 0.5f;

            if (s.ElapsedSec < SuperWeaponMath.IonChargeDurationSec)
            {
                // Phase 1: Orbital Satellite Target Lock & Converging Sight Laser
                float charge = SuperWeaponMath.EvaluateIonChargeProgress(s.ElapsedSec);
                float ringR = SuperWeaponMath.IonDefaultCoreRadiusMeters * (1.65f - 0.65f * charge);
                var lockColor = new Color(0.30f, 0.92f, 1.0f, 0.60f + 0.38f * charge);
                _gizmo.AddRing(s.GroundPos, Vector3.Up, ringR, 32, lockColor, 0.12f);
                _gizmo.AddRing(s.GroundPos, Vector3.Up, ringR * 0.52f, 24, new Color(0.88f, 0.99f, 1.0f, 0.88f), 0.14f);

                // Thin intense targeting sight laser dropping from orbit
                float sightR = 0.08f + 0.22f * charge * charge;
                s.CoreShell.Visible = true;
                s.CoreShell.GlobalPosition = s.GroundPos + Vector3.Up * halfH;
                s.CoreShell.Scale = new Vector3(sightR, 1.0f, sightR);
                s.PlasmaShell.Visible = false;
                s.CoronaShell.Visible = false;
                s.GroundFlare.Visible = charge > 0.35f;
                s.GroundFlare.GlobalPosition = s.GroundPos + Vector3.Up * 0.35f;
                s.GroundFlare.Scale = Vector3.One * (0.4f + 1.1f * charge);
                s.ShockRingA.Visible = false;
                s.ShockRingB.Visible = false;

                s.Light.Visible = true;
                s.Light.GlobalPosition = s.GroundPos + Vector3.Up * 2.2f;
                s.Light.LightEnergy = 1.8f + 6.5f * charge;

                if (_rng.NextDouble() < 0.80)
                    SpawnIonSpark(s.GroundPos + new Vector3(RandRange(-ringR, ringR), RandRange(0.2f, 5.5f), RandRange(-ringR, ringR)),
                        convergeTo: s.GroundPos + Vector3.Up * 1.4f, isFirePhase: false);
            }
            else if (s.ElapsedSec < totalDur)
            {
                // Phase 2: Full Procedural Sky-to-Ground Volumetric Ion Energy Beam Discharge!
                float fireT = s.ElapsedSec - SuperWeaponMath.IonChargeDurationSec;
                float radius = SuperWeaponMath.EvaluateIonBeamRadius(fireT, SuperWeaponMath.IonDefaultCoreRadiusMeters);

                if (s.HasSweep)
                {
                    Vector3 toEnd = s.SweepTargetPos - s.GroundPos;
                    toEnd.Y = 0f;
                    float dist = toEnd.Length();
                    if (dist > 0.06f)
                    {
                        float step = MathF.Min(dist, SuperWeaponMath.IonSweepMaxSpeedMps * dt);
                        s.GroundPos += (toEnd / dist) * step;
                    }
                }

                if (!s.InitialBoomPlayed)
                {
                    s.InitialBoomPlayed = true;
                    SandboxServices.Instance?.Audio?.PlayBlast(s.GroundPos + Vector3.Up * 2f, radius * 2.8f);
                    SandboxServices.Instance?.Camera?.AddTrauma(0.75f);
                    SandboxServices.Instance?.Camera?.TriggerHitstop(0.038f);
                    SandboxServices.Instance?.ElementalFire?.SpawnExplosionBoom(s.GroundPos + Vector3.Up * 0.8f, radius * 1.65f, 22f);
                }

                // Multi-shell Fresnel-feathered volumetric beam (zero hard cylinder edges!)
                float flicker = 0.90f + 0.16f * MathF.Sin(_animTime * 52f);
                float normR = radius / SuperWeaponMath.IonDefaultCoreRadiusMeters;
                Vector3 colPos = s.GroundPos + Vector3.Up * halfH;

                bool show = radius > 0.05f;
                // 1) Blazing narrow white-hot inner laser core
                s.CoreShell.Visible = show;
                s.CoreShell.GlobalPosition = colPos;
                s.CoreShell.Scale = new Vector3(radius * 0.42f * flicker, 1.0f, radius * 0.42f * flicker);

                // 2) Streaming electric cyan-azure plasma filament body
                s.PlasmaShell.Visible = show;
                s.PlasmaShell.GlobalPosition = colPos;
                s.PlasmaShell.Scale = new Vector3(radius * 1.02f * (0.94f + 0.10f * MathF.Cos(_animTime * 37f)), 1.0f, radius * 1.02f * flicker);

                // 3) Wide softly-dissolving atmospheric ionization corona halo
                s.CoronaShell.Visible = show;
                s.CoronaShell.GlobalPosition = colPos;
                s.CoronaShell.Scale = new Vector3(radius * 1.95f, 1.0f, radius * 1.95f);

                // 4) Blazing ground impact plasma flare dome
                s.GroundFlare.Visible = show;
                s.GroundFlare.GlobalPosition = s.GroundPos + Vector3.Up * 0.55f;
                float flareS = radius * (1.28f + 0.22f * MathF.Sin(_animTime * 44f));
                s.GroundFlare.Scale = new Vector3(flareS, flareS * 0.72f, flareS);

                // 5) Dual staggered expanding ground energy shockwave rings
                float rA = (fireT * 1.45f) % 1.0f;
                float rB = (fireT * 1.45f + 0.5f) % 1.0f;
                s.ShockRingA.Visible = show;
                s.ShockRingA.GlobalPosition = s.GroundPos + Vector3.Up * (0.24f + rA * 0.55f);
                s.ShockRingA.Scale = new Vector3(radius * (1.05f + rA * 2.9f), 1.0f, radius * (1.05f + rA * 2.9f));

                s.ShockRingB.Visible = show;
                s.ShockRingB.GlobalPosition = s.GroundPos + Vector3.Up * (0.24f + rB * 0.55f);
                s.ShockRingB.Scale = new Vector3(radius * (1.05f + rB * 2.9f), 1.0f, radius * (1.05f + rB * 2.9f));

                // 6) 3 dynamic crackling helical electric lightning arcs twisting down the beam!
                if (show)
                    DrawBeamHelixArcs(s.GroundPos, radius, normR);

                s.Light.Visible = true;
                s.Light.GlobalPosition = s.GroundPos + Vector3.Up * 4.5f;
                s.Light.LightEnergy = 14.0f * normR * flicker;

                // Carve sky-to-ground column every 0.065s
                s.FireTickAccum += dt;
                if (s.FireTickAccum >= 0.065f && radius >= 0.45f)
                {
                    s.FireTickAccum = 0f;
                    var voxel = SandboxServices.Instance?.Structural as IVoxelSandboxEngine;
                    int vap = voxel?.ApplyOrbitalIonStrike(s.GroundPos, radius, solveConnectivityNow: true) ?? 0;
                    if (vap > 0)
                        SandboxServices.Instance?.Camera?.AddTrauma(0.18f);
                }

                // Intense plasma & molten sparks erupting radially from the ground crater
                for (int sp = 0; sp < 5; sp++)
                {
                    float ang = RandRange(0f, MathF.Tau);
                    Vector3 p = s.GroundPos + new Vector3(MathF.Cos(ang) * radius * 0.85f, RandRange(0.25f, 10.0f), MathF.Sin(ang) * radius * 0.85f);
                    SpawnIonSpark(p, s.GroundPos, isFirePhase: true);
                }
            }
            else
            {
                CleanupStrikeNodes(s);
                _strikes.RemoveAt(i);
            }
        }

        if (_strikes.Count == 0)
            _scriptedOverride = false;

        UpdateSparks(dt);
    }

    private void DrawBeamHelixArcs(Vector3 groundPos, float radius, float alphaScale)
    {
        const int segs = 20;
        float beamHeight = 26.0f;
        Color arcWhite = new(0.92f, 0.99f, 1.0f, 0.92f * alphaScale);
        Color arcCyan = new(0.26f, 0.88f, 1.0f, 0.82f * alphaScale);
        Color arcViolet = new(0.45f, 0.52f, 1.0f, 0.68f * alphaScale);

        for (int strand = 0; strand < 3; strand++)
        {
            float baseAng = strand * (MathF.Tau / 3.0f) - _animTime * (10.5f + strand * 3.0f);
            float orbitR = radius * (0.48f + strand * 0.28f);
            Color col = strand == 0 ? arcWhite : (strand == 1 ? arcCyan : arcViolet);
            Vector3 prev = Vector3.Zero;

            for (int k = 0; k <= segs; k++)
            {
                float u = k / (float)segs;
                float y = u * beamHeight;
                float twist = baseAng + u * 13.5f;
                float jag = MathF.Sin(_animTime * 48f + k * 4.3f + strand * 2.1f) * radius * 0.26f;
                float r = MathF.Max(0.15f, orbitR + jag);
                Vector3 pt = groundPos + new Vector3(MathF.Cos(twist) * r, y, MathF.Sin(twist) * r);
                if (k > 0)
                    _gizmo.AddLine(prev, pt, col);
                prev = pt;
            }
        }

        // Ground radial plasma flare arcs crackling outward across the crater lip
        for (int b = 0; b < 5; b++)
        {
            float a = b * (MathF.Tau / 5.0f) + _animTime * 7.5f;
            Vector3 p0 = groundPos + new Vector3(MathF.Cos(a) * radius * 0.35f, 0.3f, MathF.Sin(a) * radius * 0.35f);
            Vector3 p1 = groundPos + new Vector3(MathF.Cos(a + 0.18f) * radius * 1.1f, 0.65f, MathF.Sin(a + 0.18f) * radius * 1.1f);
            Vector3 p2 = groundPos + new Vector3(MathF.Cos(a - 0.12f) * radius * 1.85f, 0.15f, MathF.Sin(a - 0.12f) * radius * 1.85f);
            _gizmo.AddLine(p0, p1, arcWhite);
            _gizmo.AddLine(p1, p2, arcCyan);
        }
    }

    private Material BuildIonBeamMaterial(Color core, Color mid, Color outer, float intensity, float edgePower, float scrollSpeed, float streakDensity, float opacity)
    {
        if (_ionBeamShader != null)
        {
            var shMat = new ShaderMaterial { Shader = _ionBeamShader };
            shMat.SetShaderParameter("core_color", core);
            shMat.SetShaderParameter("mid_color", mid);
            shMat.SetShaderParameter("outer_color", outer);
            shMat.SetShaderParameter("intensity", intensity);
            shMat.SetShaderParameter("edge_power", edgePower);
            shMat.SetShaderParameter("scroll_speed", scrollSpeed);
            shMat.SetShaderParameter("streak_density", streakDensity);
            shMat.SetShaderParameter("opacity_scale", opacity);
            return shMat;
        }

        return new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(mid.R, mid.G, mid.B, opacity * 0.5f),
            EmissionEnabled = true,
            Emission = mid,
            EmissionEnergyMultiplier = intensity,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };
    }

    private ActiveIonStrike SpawnStrike(Vector3 groundPos, Vector3? sweepTarget)
    {
        // Open-ended cylinders (CapTop = false, CapBottom = false) so there are ZERO hard flat circular endcaps!
        var beamMesh = new CylinderMesh
        {
            TopRadius = 1.0f,
            BottomRadius = 1.0f,
            Height = SuperWeaponMath.IonBeamSkyHeightMeters,
            RadialSegments = 32,
            Rings = 8,
            CapTop = false,
            CapBottom = false
        };

        var coronaNode = new MeshInstance3D
        {
            Mesh = beamMesh,
            MaterialOverride = BuildIonBeamMaterial(
                new Color(0.55f, 0.90f, 1.0f),
                new Color(0.18f, 0.65f, 1.0f),
                new Color(0.28f, 0.22f, 0.95f),
                intensity: 1.9f, edgePower: 4.5f, scrollSpeed: 3.6f, streakDensity: 8.0f, opacity: 0.52f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(coronaNode);

        var plasmaNode = new MeshInstance3D
        {
            Mesh = beamMesh,
            MaterialOverride = BuildIonBeamMaterial(
                new Color(0.95f, 0.99f, 1.0f),
                new Color(0.24f, 0.92f, 1.0f),
                new Color(0.16f, 0.44f, 1.0f),
                intensity: 3.8f, edgePower: 3.0f, scrollSpeed: 6.4f, streakDensity: 13.0f, opacity: 0.84f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(plasmaNode);

        var coreNode = new MeshInstance3D
        {
            Mesh = beamMesh,
            MaterialOverride = BuildIonBeamMaterial(
                new Color(1.0f, 1.0f, 1.0f),
                new Color(0.76f, 0.97f, 1.0f),
                new Color(0.28f, 0.88f, 1.0f),
                intensity: 6.8f, edgePower: 2.1f, scrollSpeed: 9.8f, streakDensity: 18.0f, opacity: 0.96f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(coreNode);

        // Soft Fresnel-feathered blazing ground impact plasma flare dome
        var flareMesh = new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 20, Rings = 12 };
        var flareNode = new MeshInstance3D
        {
            Mesh = flareMesh,
            MaterialOverride = BuildIonBeamMaterial(
                new Color(1.0f, 1.0f, 1.0f),
                new Color(0.45f, 0.94f, 1.0f),
                new Color(0.20f, 0.50f, 1.0f),
                intensity: 4.6f, edgePower: 2.4f, scrollSpeed: 7.5f, streakDensity: 10.0f, opacity: 0.86f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(flareNode);

        var ringMesh = new TorusMesh
        {
            InnerRadius = 0.90f,
            OuterRadius = 1.0f,
            Rings = 28,
            RingSegments = 10
        };
        var ringMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.45f, 0.94f, 1.0f, 0.55f),
            EmissionEnabled = true,
            Emission = new Color(0.45f, 0.95f, 1.0f),
            EmissionEnergyMultiplier = 3.2f
        };
        var ringA = new MeshInstance3D { Mesh = ringMesh, MaterialOverride = ringMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Visible = false };
        var ringB = new MeshInstance3D { Mesh = ringMesh, MaterialOverride = ringMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Visible = false };
        AddChild(ringA);
        AddChild(ringB);

        var light = new OmniLight3D
        {
            LightColor = new Color(0.35f, 0.90f, 1.0f),
            OmniRange = 24.0f,
            OmniAttenuation = 1.30f,
            LightEnergy = 4.5f,
            ShadowEnabled = false,
            Visible = false
        };
        AddChild(light);

        var strike = new ActiveIonStrike
        {
            GroundPos = new Vector3(groundPos.X, 0f, groundPos.Z),
            SweepTargetPos = sweepTarget.HasValue ? new Vector3(sweepTarget.Value.X, 0f, sweepTarget.Value.Z) : groundPos,
            HasSweep = sweepTarget.HasValue,
            CoronaShell = coronaNode,
            PlasmaShell = plasmaNode,
            CoreShell = coreNode,
            GroundFlare = flareNode,
            ShockRingA = ringA,
            ShockRingB = ringB,
            Light = light
        };
        _strikes.Add(strike);

        SandboxServices.Instance?.Audio?.PlayUiClick(1.45f);
        SandboxServices.Instance?.NotifyStatusToast("Orbital Ion Cannon: Target locked — firing!");
        return strike;
    }

    private static void CleanupStrikeNodes(ActiveIonStrike s)
    {
        if (GodotObject.IsInstanceValid(s.CoronaShell)) s.CoronaShell.QueueFree();
        if (GodotObject.IsInstanceValid(s.PlasmaShell)) s.PlasmaShell.QueueFree();
        if (GodotObject.IsInstanceValid(s.CoreShell)) s.CoreShell.QueueFree();
        if (GodotObject.IsInstanceValid(s.GroundFlare)) s.GroundFlare.QueueFree();
        if (GodotObject.IsInstanceValid(s.ShockRingA)) s.ShockRingA.QueueFree();
        if (GodotObject.IsInstanceValid(s.ShockRingB)) s.ShockRingB.QueueFree();
        if (GodotObject.IsInstanceValid(s.Light)) s.Light.QueueFree();
    }

    private void SpawnIonSpark(Vector3 pos, Vector3 convergeTo, bool isFirePhase)
    {
        ref IonSpark sp = ref _sparks[_sparkCursor];
        _sparkCursor = (_sparkCursor + 1) % SparkPoolSize;

        Vector3 vel;
        if (!isFirePhase)
        {
            Vector3 toC = convergeTo - pos;
            vel = (toC.LengthSquared() > 1e-4f ? toC.Normalized() : Vector3.Up) * RandRange(4.5f, 9.5f);
            sp.Color = new Color(0.45f, 0.96f, 1.0f, 0.95f);
        }
        else
        {
            Vector3 outV = pos - convergeTo;
            outV.Y = 0f;
            outV = outV.LengthSquared() > 1e-4f ? outV.Normalized() : Vector3.Right;
            vel = outV * RandRange(6.0f, 16.5f) + Vector3.Up * RandRange(4.5f, 15.0f);
            sp.Color = _rng.NextDouble() < 0.60
                ? new Color(0.48f, 0.95f, 1.0f, 0.96f)
                : new Color(1.0f, 0.85f, 0.45f, 0.96f);
        }

        sp.Active = true;
        sp.Pos = pos;
        sp.Vel = vel;
        sp.Age = 0f;
        sp.Lifetime = RandRange(0.24f, 0.60f);
        sp.Size = RandRange(0.75f, 1.60f);
    }

    private void UpdateSparks(float dt)
    {
        int cap = _sparkMultiMesh.InstanceCount;
        int visible = 0;
        for (int i = 0; i < SparkPoolSize && visible < cap; i++)
        {
            ref IonSpark sp = ref _sparks[i];
            if (!sp.Active) continue;
            sp.Age += dt;
            if (sp.Age >= sp.Lifetime)
            {
                sp.Active = false;
                continue;
            }
            sp.Vel.Y -= 12.5f * dt;
            sp.Pos += sp.Vel * dt;
            float fade = 1.0f - (sp.Age / sp.Lifetime);
            Vector3 dir = sp.Vel.LengthSquared() > 1e-4f ? sp.Vel.Normalized() : Vector3.Up;
            Basis b = Basis.LookingAt(dir, MathF.Abs(dir.Y) > 0.95f ? Vector3.Right : Vector3.Up);
            b = b.Scaled(new Vector3(MathF.Max(0.05f, sp.Size * fade), MathF.Max(0.05f, sp.Size * fade), MathF.Max(0.05f, sp.Size * (0.9f + fade))));
            _sparkMultiMesh.SetInstanceTransform(visible, new Transform3D(b, sp.Pos));
            _sparkMultiMesh.SetInstanceColor(visible, new Color(sp.Color.R, sp.Color.G, sp.Color.B, fade));
            visible++;
        }
        _sparkMultiMesh.VisibleInstanceCount = visible;
    }

    private bool TryResolveGroundTarget(Camera3D camera, Vector2 screenPos, out Vector3 groundPos)
    {
        if (ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out _))
        {
            groundPos = new Vector3(hitPos.X, 0f, hitPos.Z);
            return true;
        }
        groundPos = Vector3.Zero;
        return false;
    }

    private float RandRange(float min, float max) => min + (float)_rng.NextDouble() * (max - min);
}
