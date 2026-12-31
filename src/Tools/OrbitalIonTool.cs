using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool [I] Orbital Ion Cannon (hotkey I):
/// - Left-click: locks an orbital satellite reticle onto the target (0.78s spin-up charge + vertical
///   targeting laser + converging energy sparks), then unleashes a colossal sky-to-ground ion beam
///   (1.65s) that vaporizes EVERY material (including Structural Steel &amp; Reinforced Concrete) straight
///   down to ground level, ignites scorched wood rims, cascades glass/CryoIce, and detonates fuel tankers.
/// - Right-click hold &amp; drag: sweeps an active Orbital Ion beam across structures!
/// </summary>
public partial class OrbitalIonTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.OrbitalIon;

    private const int SparkPoolSize = 140;

    private sealed class ActiveIonStrike
    {
        public Vector3 GroundPos;
        public Vector3 SweepTargetPos;
        public bool HasSweep;
        public float ElapsedSec;
        public float FireTickAccum;
        public bool InitialBoomPlayed;
        public MeshInstance3D OuterBeam = null!;
        public MeshInstance3D CoreBeam = null!;
        public MeshInstance3D ShockRing = null!;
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
        _gizmo = new GizmoCanvas("OrbitalIonGizmo");
        AddChild(_gizmo.Instance);

        var sparkMesh = new BoxMesh { Size = new Vector3(0.11f, 0.11f, 0.42f) };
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
            Mesh = sparkMesh,
            InstanceCount = SparkPoolSize,
            VisibleInstanceCount = 0
        };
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

        _gizmo.Clear();
        if (!pointerOverUi && !SandboxServices.Instance!.SuppressToolHoverPreviews)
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
                _gizmo.AddLine(hoverPos + Vector3.Up * 0.1f, hoverPos + Vector3.Up * 16f, new Color(0.35f, 0.92f, 1.0f, 0.45f));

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
        // Active strike progression is driven from TickActiveStrikes so strikes finish even if tool changes
    }

    /// <summary>Called every frame by ToolController so active orbital strikes finish cleanly regardless of active tool.</summary>
    public void TickActiveStrikes(float dt)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        _animTime += dt;
        float totalDur = SuperWeaponMath.IonChargeDurationSec + SuperWeaponMath.IonFireDurationSec;

        for (int i = _strikes.Count - 1; i >= 0; i--)
        {
            ActiveIonStrike s = _strikes[i];
            s.ElapsedSec += dt;

            if (s.ElapsedSec < SuperWeaponMath.IonChargeDurationSec)
            {
                // Phase 1: Satellite Orbital Lock-On & Charge Convergence
                float charge = SuperWeaponMath.EvaluateIonChargeProgress(s.ElapsedSec);
                float ringR = SuperWeaponMath.IonDefaultCoreRadiusMeters * (1.55f - 0.55f * charge);
                var lockColor = new Color(0.30f, 0.92f, 1.0f, 0.60f + 0.38f * charge);
                _gizmo.AddRing(s.GroundPos, Vector3.Up, ringR, 32, lockColor, 0.12f);
                _gizmo.AddRing(s.GroundPos, Vector3.Up, ringR * 0.55f, 24, new Color(0.85f, 0.98f, 1.0f, 0.85f), 0.14f);

                // Thin vertical laser sight-line dropping from orbital altitude
                float sightR = 0.06f + 0.14f * charge * charge;
                s.CoreBeam.Visible = true;
                s.CoreBeam.GlobalPosition = s.GroundPos + Vector3.Up * (SuperWeaponMath.IonBeamSkyHeightMeters * 0.5f);
                s.CoreBeam.Scale = new Vector3(sightR, 1.0f, sightR);
                s.OuterBeam.Visible = false;
                s.ShockRing.Visible = false;

                s.Light.Visible = true;
                s.Light.GlobalPosition = s.GroundPos + Vector3.Up * 2.2f;
                s.Light.LightEnergy = 1.5f + 5.5f * charge;

                if (_rng.NextDouble() < 0.75)
                    SpawnIonSpark(s.GroundPos + new Vector3(RandRange(-ringR, ringR), RandRange(0.2f, 4.5f), RandRange(-ringR, ringR)),
                        convergeTo: s.GroundPos + Vector3.Up * 1.4f, isFirePhase: false);
            }
            else if (s.ElapsedSec < totalDur)
            {
                // Phase 2: Full Sky-to-Ground Orbital Ion Beam Discharge!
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
                    SandboxServices.Instance?.Audio?.PlayBlast(s.GroundPos + Vector3.Up * 2f, radius * 2.6f);
                    SandboxServices.Instance?.Camera?.AddTrauma(0.68f);
                    SandboxServices.Instance?.Camera?.TriggerHitstop(0.035f);
                    SandboxServices.Instance?.ElementalFire?.SpawnExplosionBoom(s.GroundPos + Vector3.Up * 0.8f, radius * 1.55f, 18f);
                }

                // Update colossal vertical sky-to-ground cylinder visuals
                float flicker = 0.92f + 0.14f * MathF.Sin(_animTime * 46f);
                float halfH = SuperWeaponMath.IonBeamSkyHeightMeters * 0.5f;
                s.OuterBeam.Visible = radius > 0.05f;
                s.OuterBeam.GlobalPosition = s.GroundPos + Vector3.Up * halfH;
                s.OuterBeam.Scale = new Vector3(radius * 1.18f * flicker, 1.0f, radius * 1.18f * flicker);

                s.CoreBeam.Visible = radius > 0.05f;
                s.CoreBeam.GlobalPosition = s.GroundPos + Vector3.Up * halfH;
                s.CoreBeam.Scale = new Vector3(radius * 0.54f, 1.0f, radius * 0.54f);

                float ringExpand = (fireT * 1.35f) % 1.0f;
                float ringRad = radius * (1.0f + ringExpand * 2.8f);
                s.ShockRing.Visible = radius > 0.1f;
                s.ShockRing.GlobalPosition = s.GroundPos + Vector3.Up * (0.28f + ringExpand * 0.9f);
                s.ShockRing.Scale = new Vector3(ringRad, 1.0f, ringRad);

                s.Light.Visible = true;
                s.Light.GlobalPosition = s.GroundPos + Vector3.Up * 4.2f;
                s.Light.LightEnergy = 11.5f * (radius / SuperWeaponMath.IonDefaultCoreRadiusMeters) * flicker;

                // Carve sky-to-ground column every 0.065s
                s.FireTickAccum += dt;
                if (s.FireTickAccum >= 0.065f && radius >= 0.45f)
                {
                    s.FireTickAccum = 0f;
                    var voxel = SandboxServices.Instance?.Structural as IVoxelSandboxEngine;
                    int vap = voxel?.ApplyOrbitalIonStrike(s.GroundPos, radius, solveConnectivityNow: true) ?? 0;
                    if (vap > 0)
                        SandboxServices.Instance?.Camera?.AddTrauma(0.16f);
                }

                // Intense plasma sparks & debris flash erupting radially around ground crater
                for (int sp = 0; sp < 4; sp++)
                {
                    float ang = RandRange(0f, MathF.Tau);
                    Vector3 p = s.GroundPos + new Vector3(MathF.Cos(ang) * radius * 0.9f, RandRange(0.2f, 8.5f), MathF.Sin(ang) * radius * 0.9f);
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

    private ActiveIonStrike SpawnStrike(Vector3 groundPos, Vector3? sweepTarget)
    {
        var outerMesh = new CylinderMesh
        {
            TopRadius = 1.0f,
            BottomRadius = 1.0f,
            Height = SuperWeaponMath.IonBeamSkyHeightMeters,
            RadialSegments = 24
        };
        var outerMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.12f, 0.72f, 1.0f, 0.52f),
            EmissionEnabled = true,
            Emission = new Color(0.22f, 0.86f, 1.0f),
            EmissionEnergyMultiplier = 3.2f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };
        var outerNode = new MeshInstance3D
        {
            Mesh = outerMesh,
            MaterialOverride = outerMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(outerNode);

        var coreMesh = new CylinderMesh
        {
            TopRadius = 1.0f,
            BottomRadius = 1.0f,
            Height = SuperWeaponMath.IonBeamSkyHeightMeters,
            RadialSegments = 18
        };
        var coreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.92f, 0.99f, 1.0f, 0.95f),
            EmissionEnabled = true,
            Emission = new Color(0.92f, 0.98f, 1.0f),
            EmissionEnergyMultiplier = 5.0f
        };
        var coreNode = new MeshInstance3D
        {
            Mesh = coreMesh,
            MaterialOverride = coreMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(coreNode);

        var ringMesh = new TorusMesh
        {
            InnerRadius = 0.84f,
            OuterRadius = 1.0f,
            Rings = 24,
            RingSegments = 10
        };
        var ringMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.32f, 0.92f, 1.0f, 0.65f),
            EmissionEnabled = true,
            Emission = new Color(0.38f, 0.94f, 1.0f),
            EmissionEnergyMultiplier = 3.0f
        };
        var ringNode = new MeshInstance3D
        {
            Mesh = ringMesh,
            MaterialOverride = ringMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(ringNode);

        var light = new OmniLight3D
        {
            LightColor = new Color(0.35f, 0.88f, 1.0f),
            OmniRange = 22.0f,
            OmniAttenuation = 1.35f,
            LightEnergy = 4.0f,
            ShadowEnabled = false,
            Visible = false
        };
        AddChild(light);

        var strike = new ActiveIonStrike
        {
            GroundPos = new Vector3(groundPos.X, 0f, groundPos.Z),
            SweepTargetPos = sweepTarget.HasValue ? new Vector3(sweepTarget.Value.X, 0f, sweepTarget.Value.Z) : groundPos,
            HasSweep = sweepTarget.HasValue,
            OuterBeam = outerNode,
            CoreBeam = coreNode,
            ShockRing = ringNode,
            Light = light
        };
        _strikes.Add(strike);

        SandboxServices.Instance?.Audio?.PlayUiClick(1.45f);
        SandboxServices.Instance?.NotifyStatusToast("Orbital Ion Cannon: Target locked — firing!");
        return strike;
    }

    private static void CleanupStrikeNodes(ActiveIonStrike s)
    {
        if (GodotObject.IsInstanceValid(s.OuterBeam)) s.OuterBeam.QueueFree();
        if (GodotObject.IsInstanceValid(s.CoreBeam)) s.CoreBeam.QueueFree();
        if (GodotObject.IsInstanceValid(s.ShockRing)) s.ShockRing.QueueFree();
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
            vel = outV * RandRange(5.5f, 15.0f) + Vector3.Up * RandRange(4.0f, 14.0f);
            sp.Color = _rng.NextDouble() < 0.55
                ? new Color(0.48f, 0.95f, 1.0f, 0.96f)
                : new Color(1.0f, 0.85f, 0.45f, 0.96f);
        }

        sp.Active = true;
        sp.Pos = pos;
        sp.Vel = vel;
        sp.Age = 0f;
        sp.Lifetime = RandRange(0.24f, 0.58f);
        sp.Size = RandRange(0.7f, 1.55f);
    }

    private void UpdateSparks(float dt)
    {
        int visible = 0;
        for (int i = 0; i < SparkPoolSize; i++)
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
            b = b.Scaled(new Vector3(sp.Size * fade, sp.Size * fade, sp.Size * (0.9f + fade)));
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
