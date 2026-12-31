using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool [L]: Multi-Spigot Laser Bomb (Red Plasma-Saw + Cryo Freeze variants).
/// - Left-Click throws a Red Laser Bomb (sphere studded with 12 radial spigots) along a
///   ballistic arc: after 2.0s arming, all 12 spigots blast spinning red Plasma-Saw cutting
///   lasers for 2.0s that slice through glass, wood (igniting it), brick, concrete, and steel!
/// - Right-Click throws the Freeze Laser Bomb variant: after 2.0s arming, all 12 spigots blast
///   spinning glacial cyan Cryo Freeze lasers for 2.0s that flash-freeze everything they hit
///   into glass-brittle CryoIce!
/// - Press R to toggle throw distance between Standard Throw and Close Precision Lob.
/// </summary>
public partial class LaserBombTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.LaserBomb;

    private const float ThrowCooldownSec = 0.22f;
    private const int MaxLiveBombs = 8;
    private const int SparkPoolSize = 360;

    private struct BeamSpark
    {
        public bool Active;
        public bool IsFreeze;
        public Vector3 Pos;
        public Vector3 Vel;
        public float Age;
        public float MaxAge;
        public float Size;
    }

    private GizmoCanvas _gizmo = null!;
    private Node3D _bombsContainer = null!;
    private Shader? _beamShader;
    private MultiMesh _sparkMultiMesh = null!;
    private MultiMeshInstance3D _sparkMeshInstance = null!;
    private readonly BeamSpark[] _sparks = new BeamSpark[SparkPoolSize];
    private readonly List<LaserBombBody> _bombs = new(MaxLiveBombs);
    private readonly Random _rng = new();

    private bool _isActive;
    private bool _shortLobMode;
    private float _throwCooldown;
    private float _simClock;
    private float _pulseTime;
    private int _sparkCursor;

    private bool _scriptedAimActive;
    private Vector3 _scriptedAimOrigin;
    private Vector3 _scriptedAimTarget;
    private Vector3 _scriptedAimNormal = Vector3.Up;
    private LaserBombVariant _scriptedAimVariant = LaserBombVariant.RedPlasma;

    public bool IsScriptedOverride => _scriptedAimActive;

    public int ActiveBombCount
    {
        get
        {
            PruneBombs();
            int count = 0;
            for (int i = 0; i < _bombs.Count; i++)
            {
                if (_bombs[i].IsActiveInWorld)
                    count++;
            }
            return count;
        }
    }

    public override void _Ready()
    {
        Name = "LaserBombTool";

        _gizmo = new GizmoCanvas("LaserBombAimGizmo");
        AddChild(_gizmo.Instance);

        _bombsContainer = new Node3D { Name = "ActiveLaserBombs" };
        AddChild(_bombsContainer);

        _beamShader = ResourceLoader.Load<Shader>("res://assets/shaders/orbital_ion_beam.gdshader");

        // Shared GPU-instanced molten spark & frost crystal pool across all active Laser Bombs
        var sparkMesh = new BoxMesh { Size = new Vector3(0.055f, 0.055f, 0.24f) };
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

        _sparkMeshInstance = new MultiMeshInstance3D
        {
            Name = "LaserBombSparks",
            Multimesh = _sparkMultiMesh,
            MaterialOverride = sparkMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            ExtraCullMargin = 48.0f
        };
        AddChild(_sparkMeshInstance);

        if (SandboxServices.Instance != null)
            SandboxServices.Instance.AntimatterTriggered += OnAntimatterTriggered;
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null)
            SandboxServices.Instance.AntimatterTriggered -= OnAntimatterTriggered;
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind?.IsRewinding ?? false)
        {
            float mult = (rewind as DestructionSandbox.Rewind.TimeRewindEngine)?.RewindSpeedMultiplier ?? 1.8f;
            _simClock = MathF.Max(0f, _simClock - dt * mult);
        }
        else
        {
            _simClock += dt;
        }
    }

    public void OnActivated()
    {
        _isActive = true;
        _gizmo.Clear();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public void ClearActiveState()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        PruneBombs();
    }

    public void ClearAllBombs()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        for (int i = 0; i < _bombs.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_bombs[i]))
                _bombs[i].QueueFree();
        }
        _bombs.Clear();
        for (int i = 0; i < SparkPoolSize; i++)
            _sparks[i].Active = false;
        if (_sparkMultiMesh != null)
            _sparkMultiMesh.VisibleInstanceCount = 0;
    }

    public void TickActiveBombs(float dt)
    {
        _pulseTime += dt;
        if (_throwCooldown > 0f)
            _throwCooldown = MathF.Max(0f, _throwCooldown - dt);
        UpdateSparks(dt);
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
            if (key.Keycode == Key.R)
            {
                _shortLobMode = !_shortLobMode;
                SandboxServices.Instance?.NotifyStatusToast(
                    _shortLobMode ? "Laser Bomb: Close Precision Lob" : "Laser Bomb: Standard Throw");
                SandboxServices.Instance?.Audio?.PlayUiClick(_shortLobMode ? 1.15f : 1.35f);
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Left || mb.ButtonIndex == MouseButton.Right)
            {
                if (_throwCooldown > 0f) return;
                LaserBombVariant variant = mb.ButtonIndex == MouseButton.Right
                    ? LaserBombVariant.CryoFreeze
                    : LaserBombVariant.RedPlasma;

                if (TryThrowAtCursor(camera, mb.Position, variant, _shortLobMode) != null)
                {
                    _throwCooldown = ThrowCooldownSec;
                    GetViewport().SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive) return;

        if (_scriptedAimActive)
        {
            DrawThrowPreviewArc(_scriptedAimOrigin, _scriptedAimTarget, _scriptedAimNormal, _scriptedAimVariant, _shortLobMode);
            return;
        }

        bool suppressHover = SandboxServices.Instance?.SuppressToolHoverPreviews ?? false;
        if (pointerOverUi || suppressHover)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out Vector3 aimNormal, out _))
        {
            _gizmo.Clear();
            return;
        }

        Vector3 target = aimPos + aimNormal * 0.24f;
        Vector3 origin = ToGd(DynamiteThrowMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), _shortLobMode));
        DrawThrowPreviewArc(origin, target, aimNormal, LaserBombVariant.RedPlasma, _shortLobMode);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    // =========================================================================
    // Public Throw & Scripted Showcase API
    // =========================================================================

    public void SetScriptedAimPreview(
        Vector3 origin,
        Vector3 target,
        Vector3 surfaceNormal,
        LaserBombVariant variant = LaserBombVariant.RedPlasma)
    {
        _scriptedAimActive = true;
        _scriptedAimOrigin = origin;
        _scriptedAimTarget = target;
        _scriptedAimNormal = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        _scriptedAimVariant = variant;
        DrawThrowPreviewArc(_scriptedAimOrigin, _scriptedAimTarget, _scriptedAimNormal, _scriptedAimVariant, shortLob: false);
    }

    public void ClearScriptedAimPreview()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public LaserBombBody? TryThrowAtCursor(
        Camera3D camera,
        Vector2 screenPos,
        LaserBombVariant variant = LaserBombVariant.RedPlasma,
        bool shortLob = false)
    {
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out Vector3 aimNormal, out _))
            return null;

        Vector3 target = aimPos + aimNormal * 0.26f;
        Vector3 origin = ToGd(DynamiteThrowMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), shortLob));
        return ThrowLaserBomb(origin, target, variant, shortLob);
    }

    public LaserBombBody? ThrowLaserBomb(
        Vector3 origin,
        Vector3 target,
        LaserBombVariant variant = LaserBombVariant.RedPlasma,
        bool shortLob = false,
        float armDurationSec = LaserBombMath.ArmDurationSec,
        float fireDurationSec = LaserBombMath.FireDurationSec)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return null;

        PruneBombs();
        EnforceLiveCap();

        Vector3 vel = ToGd(DynamiteThrowMath.SolveBallisticThrow(ToNum(origin), ToNum(target), shortLob, out _));
        Vector3 throwRight = vel.Cross(Vector3.Up);
        throwRight = throwRight.LengthSquared() > 1e-4f ? throwRight.Normalized() : Vector3.Right;
        Vector3 spin = throwRight * (shortLob ? 3.2f : 5.4f) + new Vector3(0f, 2.2f, 0f);

        int bodyId = PropPhysicsUtil.AllocatePropBodyId();
        var bomb = new LaserBombBody();
        _bombsContainer.AddChild(bomb);
        bomb.Initialize(
            bodyId,
            variant,
            origin,
            vel,
            spin,
            _simClock,
            _beamShader,
            SpawnBeamSpark,
            armDurationSec,
            fireDurationSec);
        _bombs.Add(bomb);

        SandboxServices.Instance?.Audio?.PlayUiClick(variant == LaserBombVariant.CryoFreeze ? 1.48f : 1.24f);
        return bomb;
    }

    // =========================================================================
    // Aim Arc Preview & Shared Spark/Frost Pool
    // =========================================================================

    private void DrawThrowPreviewArc(
        Vector3 origin,
        Vector3 target,
        Vector3 normal,
        LaserBombVariant variant,
        bool shortLob)
    {
        _gizmo.Clear();

        bool isFreeze = variant == LaserBombVariant.CryoFreeze;
        Color arcColor = isFreeze
            ? new Color(0.24f, 0.88f, 1.0f, 0.90f)
            : new Color(1.0f, 0.24f, 0.16f, 0.92f);
        Color ringColor = isFreeze
            ? new Color(0.68f, 0.96f, 1.0f, 0.92f)
            : new Color(1.0f, 0.48f, 0.22f, 0.92f);

        NumVec3 velNum = DynamiteThrowMath.SolveBallisticThrow(ToNum(origin), ToNum(target), shortLob, out float flightSec);
        const int segs = 22;
        Vector3 prev = origin;
        for (int i = 1; i <= segs; i++)
        {
            float t = (i / (float)segs) * flightSec;
            Vector3 p = ToGd(DynamiteThrowMath.SampleArcPoint(ToNum(origin), velNum, t));
            if ((i & 1) == 1)
                _gizmo.AddLine(prev, p, arcColor);
            prev = p;
        }

        float pulse = 0.85f + 0.15f * MathF.Sin(_pulseTime * 8.0f);
        _gizmo.AddRing(target, normal, 0.55f * pulse, 20, ringColor, 0.04f);
        // Subtle radial star ticks hinting at the 12-spigot omni-laser burst
        for (int k = 0; k < 6; k++)
        {
            float ang = k * (Mathf.Tau / 6.0f) + _pulseTime * 0.9f;
            Vector3 dir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            _gizmo.AddLine(target + dir * 0.65f, target + dir * 1.45f, arcColor);
        }
        _gizmo.Commit();
    }

    private void SpawnBeamSpark(Vector3 pos, Vector3 normal, bool isFreeze)
    {
        ref BeamSpark sp = ref _sparks[_sparkCursor];
        _sparkCursor = (_sparkCursor + 1) % SparkPoolSize;

        Vector3 n = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
        Vector3 rand = new Vector3(
            (float)_rng.NextDouble() * 2f - 1f,
            (float)_rng.NextDouble() * 1.4f + 0.2f,
            (float)_rng.NextDouble() * 2f - 1f);

        sp.Active = true;
        sp.IsFreeze = isFreeze;
        sp.Pos = pos;
        sp.Vel = n * (isFreeze ? RandRange(1.4f, 4.2f) : RandRange(2.4f, 7.6f)) + rand * (isFreeze ? 1.8f : 3.4f);
        sp.Age = 0f;
        sp.MaxAge = isFreeze ? RandRange(0.32f, 0.68f) : RandRange(0.22f, 0.52f);
        sp.Size = isFreeze ? RandRange(0.95f, 1.55f) : RandRange(0.85f, 1.45f);
    }

    private void UpdateSparks(float dt)
    {
        if (_sparkMultiMesh == null) return;

        int visible = 0;
        for (int i = 0; i < SparkPoolSize; i++)
        {
            ref BeamSpark sp = ref _sparks[i];
            if (!sp.Active) continue;

            sp.Age += dt;
            if (sp.Age >= sp.MaxAge)
            {
                sp.Active = false;
                continue;
            }

            float grav = sp.IsFreeze ? -2.8f : -13.5f;
            sp.Vel.Y += grav * dt;
            sp.Vel *= MathF.Max(0.2f, 1.0f - dt * (sp.IsFreeze ? 2.4f : 1.1f));
            sp.Pos += sp.Vel * dt;
            if (sp.Pos.Y < 0.03f)
            {
                sp.Pos.Y = 0.03f;
                sp.Vel.Y = MathF.Abs(sp.Vel.Y) * 0.35f;
                sp.Vel.X *= 0.65f;
                sp.Vel.Z *= 0.65f;
            }

            float life = 1.0f - sp.Age / sp.MaxAge;
            Vector3 dir = sp.Vel.LengthSquared() > 0.04f ? sp.Vel.Normalized() : Vector3.Up;
            Vector3 upRef = MathF.Abs(dir.Dot(Vector3.Up)) > 0.94f ? Vector3.Right : Vector3.Up;
            Basis b = Basis.LookingAt(dir, upRef);
            float s = sp.Size * (0.35f + 0.65f * life);
            Vector3 scaleVec = sp.IsFreeze ? new Vector3(s * 1.15f, s * 1.15f, s * 0.45f) : new Vector3(s, s, s * (0.85f + 0.85f * life));

            Color col = sp.IsFreeze
                ? new Color(0.68f, 0.96f, 1.0f, 0.88f * life)
                : new Color(1.0f, Mathf.Lerp(0.18f, 0.82f, life), 0.08f, 0.95f * life);

            _sparkMultiMesh.SetInstanceTransform(visible, new Transform3D(b.ScaledLocal(scaleVec), sp.Pos));
            _sparkMultiMesh.SetInstanceColor(visible, col);
            visible++;
        }

        _sparkMultiMesh.VisibleInstanceCount = visible;
    }

    private void OnAntimatterTriggered(Vector3 origin, float radiusMeters)
    {
        PruneBombs();
        float rSq = (radiusMeters + 0.45f) * (radiusMeters + 0.45f);
        for (int i = 0; i < _bombs.Count; i++)
        {
            LaserBombBody b = _bombs[i];
            if (GodotObject.IsInstanceValid(b) && b.IsActiveInWorld && b.GlobalPosition.DistanceSquaredTo(origin) <= rSq)
                b.AnnihilateSilently();
        }
    }

    private void PruneBombs()
    {
        for (int i = _bombs.Count - 1; i >= 0; i--)
        {
            if (!GodotObject.IsInstanceValid(_bombs[i]) || _bombs[i].IsQueuedForDeletion())
                _bombs.RemoveAt(i);
        }
    }

    private void EnforceLiveCap()
    {
        int live = 0;
        for (int i = 0; i < _bombs.Count; i++)
        {
            if (_bombs[i].IsActiveInWorld) live++;
        }
        if (live < MaxLiveBombs) return;

        for (int i = 0; i < _bombs.Count && live >= MaxLiveBombs; i++)
        {
            if (_bombs[i].IsActiveInWorld)
            {
                _bombs[i].AnnihilateSilently();
                live--;
            }
        }
    }

    private float RandRange(float min, float max) => min + (float)_rng.NextDouble() * (max - min);
    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
}
