using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool [C] Freeze Ray / Cryo Bomb (hotkey C):
/// - Left-click &amp; hold-drag: projects a continuous glacial cyan-white Cryo Freeze Ray that flash-freezes
///   walls, vehicles, and burning structures into brittle crystalline CryoIce (extinguishing fire) so any
///   subsequent impact, blast, or tap shatters the frozen region like glass!
/// - Right-click: throws a spinning liquid-nitrogen Cryo Bomb along a frosted parabolic arc that detonates
///   into a 3.65m flash-freeze dome + crystalline frost shockwave ring.
/// </summary>
public partial class CryoFreezeTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.CryoFreeze;

    private const int CrystalPoolSize = 140;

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

    private GizmoCanvas _gizmo = null!;
    private MeshInstance3D _beamCone = null!;
    private OmniLight3D _rayLight = null!;
    private MultiMeshInstance3D _crystalInst = null!;
    private MultiMesh _crystalMultiMesh = null!;

    private readonly FrostCrystal[] _crystals = new FrostCrystal[CrystalPoolSize];
    private int _crystalCursor;
    private readonly List<FlyingCryoBomb> _bombs = new(6);
    private readonly List<FrostDomeRing> _domes = new(6);
    private readonly Random _rng = new(5411);

    private bool _isActive;
    private bool _isRayHeld;
    private float _rayFreezeTimer;
    private float _animTime;

    private bool _scriptedBeamActive;
    private Vector3 _scriptedBeamOrigin;
    private Vector3 _scriptedBeamTarget;

    public bool IsScriptedOverride => _scriptedBeamActive || _bombs.Count > 0 || _domes.Count > 0;

    public override void _Ready()
    {
        Name = "CryoFreezeTool";
        _gizmo = new GizmoCanvas("CryoFreezeGizmo");
        AddChild(_gizmo.Instance);

        var coneMesh = new CylinderMesh
        {
            TopRadius = 0.08f,
            BottomRadius = 0.85f,
            Height = 1.0f,
            RadialSegments = 16
        };
        var coneMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(0.55f, 0.94f, 1.0f, 0.42f),
            EmissionEnabled = true,
            Emission = new Color(0.45f, 0.92f, 1.0f),
            EmissionEnergyMultiplier = 2.6f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };
        _beamCone = new MeshInstance3D
        {
            Name = "CryoBeamCone",
            Mesh = coneMesh,
            MaterialOverride = coneMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_beamCone);

        _rayLight = new OmniLight3D
        {
            LightColor = new Color(0.50f, 0.92f, 1.0f),
            OmniRange = 9.0f,
            LightEnergy = 3.2f,
            ShadowEnabled = false,
            Visible = false
        };
        AddChild(_rayLight);

        var crystalMesh = new BoxMesh { Size = new Vector3(0.14f, 0.14f, 0.14f) };
        var crystalMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add
        };
        _crystalMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = crystalMesh,
            InstanceCount = CrystalPoolSize,
            VisibleInstanceCount = 0
        };
        _crystalInst = new MultiMeshInstance3D
        {
            Name = "CryoFrostCrystals",
            Multimesh = _crystalMultiMesh,
            MaterialOverride = crystalMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_crystalInst);
    }

    public void OnActivated()
    {
        _isActive = true;
        _isRayHeld = false;
        _rayFreezeTimer = 0f;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _isRayHeld = false;
        _beamCone.Visible = false;
        _rayLight.Visible = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _isRayHeld = false;
        _scriptedBeamActive = false;
        _beamCone.Visible = false;
        _rayLight.Visible = false;
        _gizmo.Clear();
        ClearAllCryo();
    }

    public void ClearAllCryo()
    {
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

    public void SetScriptedFreezeBeam(Vector3 origin, Vector3 target)
    {
        _scriptedBeamActive = true;
        _scriptedBeamOrigin = origin;
        _scriptedBeamTarget = target;
    }

    public void StopScriptedFreezeBeam()
    {
        _scriptedBeamActive = false;
        _beamCone.Visible = false;
        _rayLight.Visible = false;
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

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed && !pointerOverUi)
                {
                    _isRayHeld = true;
                    _rayFreezeTimer = 0.06f; // Immediate freeze tick on click
                    GetViewport().SetInputAsHandled();
                }
                else if (!mb.Pressed)
                {
                    _isRayHeld = false;
                    _beamCone.Visible = false;
                    _rayLight.Visible = false;
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right && mb.Pressed && !pointerOverUi)
            {
                if (TryResolveTarget(camera, mb.Position, out Vector3 targetPos))
                {
                    Vector3 origin = camera.GlobalPosition + (-camera.GlobalBasis.Z) * 3.0f + Vector3.Down * 1.2f;
                    ThrowCryoBomb(origin, targetPos);
                    GetViewport().SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        _gizmo.Clear();

        if (_scriptedBeamActive)
        {
            UpdateBeamVisualAndFreeze(_scriptedBeamOrigin, _scriptedBeamTarget, dt);
            return;
        }

        if (pointerOverUi || (SandboxServices.Instance?.SuppressToolHoverPreviews ?? false))
        {
            if (!_isRayHeld)
            {
                _beamCone.Visible = false;
                _rayLight.Visible = false;
            }
            return;
        }

        Vector2 mouse = GetViewport().GetMousePosition();
        if (TryResolveTarget(camera, mouse, out Vector3 targetPos))
        {
            var frostCyan = new Color(0.50f, 0.94f, 1.0f, 0.85f);
            _gizmo.AddRing(targetPos, Vector3.Up, SuperWeaponMath.CryoRayRadiusMeters, 28, frostCyan, 0.08f);

            if (_isRayHeld)
            {
                Vector3 origin = targetPos + (camera.GlobalPosition - targetPos).Normalized() * 5.2f + Vector3.Up * 1.8f;
                UpdateBeamVisualAndFreeze(origin, targetPos, dt);
            }
            else
            {
                _beamCone.Visible = false;
                _rayLight.Visible = false;
            }
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi)
    {
    }

    /// <summary>Called every frame by ToolController so flying Cryo Bombs &amp; frost domes finish cleanly.</summary>
    public void TickActiveCryo(float dt)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        _animTime += dt;

        // Tick scripted beam even if tool focus shifts slightly
        if (_scriptedBeamActive && !_isActive)
            UpdateBeamVisualAndFreeze(_scriptedBeamOrigin, _scriptedBeamTarget, dt);

        // Tick flying Cryo Bombs
        for (int i = _bombs.Count - 1; i >= 0; i--)
        {
            FlyingCryoBomb b = _bombs[i];
            b.Elapsed += dt;
            b.Vel.Y -= SuperWeaponMath.CryoGravityMps2 * dt;
            Vector3 nextPos = b.Pos + b.Vel * dt;

            // Frost mist contrail
            if (_rng.NextDouble() < 0.85)
                SpawnFrostCrystal(b.Pos, -b.Vel * 0.12f + Vector3.Up * 0.5f, 0.65f);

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

        // Tick expanding crystalline frost domes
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
                    mat.AlbedoColor = new Color(0.62f, 0.94f, 1.0f, 0.44f * (1.0f - u));
            }
        }

        UpdateCrystals(dt);
    }

    private void UpdateBeamVisualAndFreeze(Vector3 origin, Vector3 target, float dt)
    {
        Vector3 delta = target - origin;
        float len = MathF.Max(0.4f, delta.Length());
        Vector3 dir = delta / len;

        _beamCone.Visible = true;
        _beamCone.GlobalPosition = (origin + target) * 0.5f;
        Basis look = Basis.LookingAt(dir, MathF.Abs(dir.Y) > 0.95f ? Vector3.Right : Vector3.Up);
        // CylinderMesh extends along local Y, so align local Y with dir (local -Z of LookingAt)
        Basis cylBasis = new Basis(look.X, -look.Z, look.Y);
        _beamCone.GlobalTransform = new Transform3D(cylBasis.Scaled(new Vector3(1.0f, len, 1.0f)), (origin + target) * 0.5f);

        _rayLight.Visible = true;
        _rayLight.GlobalPosition = target + Vector3.Up * 0.8f;
        _rayLight.LightEnergy = 3.2f + 0.6f * MathF.Sin(_animTime * 22f);

        for (int k = 0; k < 3; k++)
        {
            float t = (float)_rng.NextDouble();
            Vector3 p = origin.Lerp(target, t) + new Vector3(RandRange(-0.35f, 0.35f), RandRange(-0.35f, 0.35f), RandRange(-0.35f, 0.35f));
            SpawnFrostCrystal(p, dir * RandRange(2.5f, 6.0f) + Vector3.Up * RandRange(0.4f, 2.0f), RandRange(0.6f, 1.3f));
        }

        _rayFreezeTimer += dt;
        if (_rayFreezeTimer >= 0.055f)
        {
            _rayFreezeTimer = 0f;
            if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine ve)
            {
                ve.ApplyCryoFreeze(target, SuperWeaponMath.CryoRayRadiusMeters, out _);
            }
        }
    }

    private void DetonateCryoBomb(Vector3 center)
    {
        float rad = SuperWeaponMath.CryoBombRadiusMeters;
        if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine ve)
        {
            ve.ApplyCryoFreeze(center, rad, out _);
        }

        SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent("glass", new NumVec3(center.X, center.Y, center.Z), 95f, true));
        SandboxServices.Instance?.Camera?.AddTrauma(0.26f);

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
            AlbedoColor = new Color(0.62f, 0.94f, 1.0f, 0.44f),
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
            MaxRadius = rad * 1.12f,
            Elapsed = 0f,
            Duration = 0.65f,
            Dome = domeNode
        });
    }

    private void SpawnFrostCrystal(Vector3 pos, Vector3 vel, float size)
    {
        ref FrostCrystal c = ref _crystals[_crystalCursor];
        _crystalCursor = (_crystalCursor + 1) % CrystalPoolSize;
        c.Active = true;
        c.Pos = pos;
        c.Vel = vel;
        c.Age = 0f;
        c.Lifetime = RandRange(0.32f, 0.78f);
        c.Size = size;
        c.Spin = RandRange(-5f, 5f);
    }

    private void UpdateCrystals(float dt)
    {
        int visible = 0;
        for (int i = 0; i < CrystalPoolSize; i++)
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
            c.Vel.Y -= 2.4f * dt;
            c.Pos += c.Vel * dt;
            float fade = 1.0f - (c.Age / c.Lifetime);
            Basis b = Basis.FromEuler(new Vector3(c.Age * c.Spin, c.Age * c.Spin * 0.7f, 0f)).Scaled(Vector3.One * (c.Size * fade));
            _crystalMultiMesh.SetInstanceTransform(visible, new Transform3D(b, c.Pos));
            _crystalMultiMesh.SetInstanceColor(visible, new Color(0.68f, 0.96f, 1.0f, fade * 0.90f));
            visible++;
        }
        _crystalMultiMesh.VisibleInstanceCount = visible;
    }

    private bool TryResolveTarget(Camera3D camera, Vector2 screenPos, out Vector3 worldPos)
    {
        return ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out worldPos, out _, out _);
    }

    private float RandRange(float min, float max) => min + (float)_rng.NextDouble() * (max - min);
}
