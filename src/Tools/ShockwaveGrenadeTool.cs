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
/// Tool [K]: Shockwave Grenade — ZERO smoke, ZERO fire, ZERO soot!
/// - Left-Click throws a bouncing 1.2s-fuse Shockwave Grenade along a ballistic arc.
/// - Right-Click throws an instant-impact Shockwave Grenade (flashes immediately on first hit!).
/// - Press R to toggle Standard Throw vs. Close Precision Lob.
/// - On detonation: crisp blinding white-cyan flash + fast expanding translucent 3D shockwave
///   dome &amp; ground pressure rings that immediately force EVERY chunk, prop, barrel, water pool,
///   and fractured building slab violently away!
/// </summary>
public partial class ShockwaveGrenadeTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.ShockwaveGrenade;

    private const float ThrowCooldownSec = 0.18f;
    private const int MaxLiveGrenades = 16;

    private sealed class ActiveShockwaveVfx
    {
        public Vector3 Origin;
        public float Age;
        public float MaxAge;
        public MeshInstance3D FlashCore = null!;
        public StandardMaterial3D FlashCoreMat = null!;
        public MeshInstance3D WaveDome = null!;
        public StandardMaterial3D WaveDomeMat = null!;
        public MeshInstance3D GroundRing = null!;
        public StandardMaterial3D GroundRingMat = null!;
        public OmniLight3D FlashLight = null!;
    }

    private GizmoCanvas _gizmo = null!;
    private Node3D _grenadesContainer = null!;
    private Node3D _vfxContainer = null!;
    private readonly List<ShockwaveGrenadeBody> _grenades = new(MaxLiveGrenades);
    private readonly List<ActiveShockwaveVfx> _activeFlashes = new(8);
    private readonly Random _rng = new();

    private SphereMesh _flashSphereMesh = null!;
    private SphereMesh _waveDomeMesh = null!;
    private TorusMesh _groundRingMesh = null!;

    private bool _isActive;
    private bool _shortLobMode;
    private float _throwCooldown;
    private float _simClock;
    private float _pulseTime;

    private bool _scriptedAimActive;
    private Vector3 _scriptedAimOrigin;
    private Vector3 _scriptedAimTarget;
    private Vector3 _scriptedAimNormal = Vector3.Up;

    public bool IsScriptedOverride => _scriptedAimActive;

    public override void _Ready()
    {
        Name = "ShockwaveGrenadeTool";

        _gizmo = new GizmoCanvas("ShockwaveAimGizmo");
        AddChild(_gizmo.Instance);

        _grenadesContainer = new Node3D { Name = "ActiveShockwaveGrenades" };
        AddChild(_grenadesContainer);

        _vfxContainer = new Node3D { Name = "ShockwaveFlashVfx" };
        AddChild(_vfxContainer);

        _flashSphereMesh = new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 20, Rings = 12 };
        _waveDomeMesh = new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 28, Rings = 16 };
        _groundRingMesh = new TorusMesh { InnerRadius = 0.88f, OuterRadius = 1.0f, Rings = 32, RingSegments = 12 };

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
        PruneGrenades();
    }

    public void ClearAllGrenades()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        for (int i = 0; i < _grenades.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_grenades[i]))
                _grenades[i].QueueFree();
        }
        _grenades.Clear();

        for (int i = 0; i < _activeFlashes.Count; i++)
            FreeFlashVfx(_activeFlashes[i]);
        _activeFlashes.Clear();
    }

    public void TickActiveShockwaves(float dt)
    {
        _pulseTime += dt;
        if (_throwCooldown > 0f)
            _throwCooldown = MathF.Max(0f, _throwCooldown - dt);

        UpdateActiveFlashes(dt);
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
                    _shortLobMode ? "Shockwave Grenade: Close Precision Lob" : "Shockwave Grenade: Standard Throw");
                SandboxServices.Instance?.Audio?.PlayUiClick(_shortLobMode ? 1.25f : 1.48f);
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
                bool impactDetonate = mb.ButtonIndex == MouseButton.Right;
                if (TryThrowAtCursor(camera, mb.Position, impactDetonate, _shortLobMode) != null)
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
            DrawThrowPreviewArc(_scriptedAimOrigin, _scriptedAimTarget, _scriptedAimNormal, _shortLobMode);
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

        Vector3 target = aimPos + aimNormal * 0.18f;
        Vector3 origin = ToGd(DynamiteThrowMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), _shortLobMode));
        DrawThrowPreviewArc(origin, target, aimNormal, _shortLobMode);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    // =========================================================================
    // Public Throw & Scripted Showcase API
    // =========================================================================

    public void SetScriptedAimPreview(Vector3 origin, Vector3 target, Vector3 surfaceNormal)
    {
        _scriptedAimActive = true;
        _scriptedAimOrigin = origin;
        _scriptedAimTarget = target;
        _scriptedAimNormal = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        DrawThrowPreviewArc(_scriptedAimOrigin, _scriptedAimTarget, _scriptedAimNormal, shortLob: false);
    }

    public void ClearScriptedAimPreview()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public ShockwaveGrenadeBody? TryThrowAtCursor(
        Camera3D camera,
        Vector2 screenPos,
        bool impactDetonate = false,
        bool shortLob = false)
    {
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out Vector3 aimNormal, out _))
            return null;

        Vector3 target = aimPos + aimNormal * 0.18f;
        Vector3 origin = ToGd(DynamiteThrowMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), shortLob));
        return ThrowShockwaveGrenade(origin, target, impactDetonate, shortLob);
    }

    public ShockwaveGrenadeBody? ThrowShockwaveGrenade(
        Vector3 origin,
        Vector3 target,
        bool impactDetonate = false,
        bool shortLob = false,
        float fuseDurationSec = ShockwaveGrenadeMath.DefaultFuseDurationSec)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return null;

        PruneGrenades();
        EnforceLiveCap();

        Vector3 vel = ToGd(DynamiteThrowMath.SolveBallisticThrow(ToNum(origin), ToNum(target), shortLob, out _));
        Vector3 throwRight = vel.Cross(Vector3.Up);
        throwRight = throwRight.LengthSquared() > 1e-4f ? throwRight.Normalized() : Vector3.Right;
        Vector3 spin = throwRight * (shortLob ? 5.5f : 9.2f)
            + new Vector3(0f, ((float)_rng.NextDouble() * 2f - 1f) * 3.0f, 0f);

        int bodyId = PropPhysicsUtil.AllocatePropBodyId();
        var grenade = new ShockwaveGrenadeBody();
        _grenadesContainer.AddChild(grenade);
        grenade.Initialize(
            bodyId,
            origin,
            vel,
            spin,
            _simClock,
            impactDetonate,
            ExecuteShockwaveFlashAt,
            fuseDurationSec);
        _grenades.Add(grenade);

        SandboxServices.Instance?.Audio?.PlayUiClick(impactDetonate ? 1.56f : 1.36f);
        return grenade;
    }

    // =========================================================================
    // Pure-Kinetic Zero-Smoke Concussion Execution + Crisp Flash/Wave VFX
    // =========================================================================

    /// <summary>
    /// Fires the instant zero-smoke Shockwave Grenade flash at <paramref name="origin"/>:
    /// 1) Fractures &amp; flings voxels/slabs outward via pure-kinetic ApplyShockwaveImpulse (zero smoke/fire/soot!),
    /// 2) Flings ALL nearby RigidBody3D props/barrels/grenades swiftly outward via Jolt sphere query,
    /// 3) Blasts water outward &amp; triggers nearby force-sensitive C4 charges,
    /// 4) Spawns ONLY a crisp blinding flash + fast translucent 3D shockwave dome (zero smoke!).
    /// </summary>
    public void ExecuteShockwaveFlashAt(Vector3 origin)
    {
        var services = SandboxServices.Instance;
        if (services?.TimeRewind?.IsRewinding ?? false)
            return;

        // 1. Pure-kinetic voxel shatter & violent outward launch of ALL newly broken & existing dynamic chunks (ZERO smoke!)
        if (services?.Structural is IVoxelSandboxEngine voxel)
        {
            voxel.ApplyShockwaveImpulse(
                origin,
                ShockwaveGrenadeMath.StructuralBreakRadiusMeters,
                ShockwaveGrenadeMath.StructuralPressureKpa,
                ShockwaveGrenadeMath.ForcePushRadiusMeters,
                ShockwaveGrenadeMath.PeakLaunchSpeedMps,
                out _);
        }

        // 2. Force EVERY interactive physics prop / barrel / grenade / dynamic rigid body around it swiftly away!
        PushAllNearbyPhysicsBodies(origin);

        // 3. Blast water pools outward & trigger impact-sensitive C4 charges!
        services?.FluidWater?.ApplyBlastImpulse(new BlastEvent(
            ToNum(origin),
            ShockwaveGrenadeMath.ForcePushRadiusMeters * 0.75f,
            ShockwaveGrenadeMath.PeakLaunchSpeedMps * 1.4f,
            0f,
            0f));
        ToolController.Instance?.C4?.ApplyExternalForce(
            origin,
            ShockwaveGrenadeMath.ForcePushRadiusMeters * 0.65f,
            forceStrength: 240f);

        // 4. Crisp blinding flash + fast expanding translucent shockwave dome & ground ring (ZERO smoke!)
        SpawnFlashAndShockwaveVfx(origin);

        // 5. Snappy concussive audio crack + tight camera jolt
        services?.Camera?.AddTrauma(0.36f);
        services?.Audio?.PlayImpact(new ImpactAudioEvent("steel", ToNum(origin), 120f, true));
    }

    private void PushAllNearbyPhysicsBodies(Vector3 origin)
    {
        PhysicsDirectSpaceState3D? spaceState = GetWorld3D()?.DirectSpaceState;
        if (spaceState == null) return;

        var shape = new SphereShape3D { Radius = ShockwaveGrenadeMath.ForcePushRadiusMeters };
        var query = new PhysicsShapeQueryParameters3D
        {
            Shape = shape,
            Transform = new Transform3D(Basis.Identity, origin),
            CollisionMask = PhysicsLayers.InteractiveProp | PhysicsLayers.SolidWorld,
            CollideWithBodies = true,
            CollideWithAreas = false
        };

        var results = spaceState.IntersectShape(query, maxResults: 96);
        NumVec3 originNum = ToNum(origin);

        for (int i = 0; i < results.Count; i++)
        {
            var dict = results[i];
            if (!dict.ContainsKey("collider") || dict["collider"].Obj is not RigidBody3D rb)
                continue;
            if (!GodotObject.IsInstanceValid(rb) || rb.Freeze || rb is VoxelIslandBody)
                continue; // VoxelIslandBody chunks were already flung with exact mass-scaled impulse in ApplyShockwaveImpulse

            NumVec3 launch = ShockwaveGrenadeMath.ComputeOutwardLaunchVelocity(
                originNum,
                ToNum(rb.GlobalPosition),
                ShockwaveGrenadeMath.ForcePushRadiusMeters,
                ShockwaveGrenadeMath.PeakLaunchSpeedMps * 1.05f);
            if (launch.LengthSquared() <= 0.04f)
                continue;

            rb.Sleeping = false;
            Vector3 launchGd = ToGd(launch);
            rb.ApplyCentralImpulse(launchGd * rb.Mass);

            Vector3 radial = rb.GlobalPosition - origin;
            Vector3 spinAxis = Vector3.Up.Cross(radial.LengthSquared() > 1e-4f ? radial.Normalized() : Vector3.Right);
            if (spinAxis.LengthSquared() > 1e-4f)
                rb.ApplyTorqueImpulse(spinAxis.Normalized() * (rb.Mass * 2.8f));
        }
    }

    private void SpawnFlashAndShockwaveVfx(Vector3 origin)
    {
        var flashCoreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
            AlbedoColor = new Color(0.96f, 0.99f, 1.0f, 0.96f),
            EmissionEnabled = true,
            Emission = new Color(0.88f, 0.97f, 1.0f),
            EmissionEnergyMultiplier = 6.5f,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        var waveDomeMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
            AlbedoColor = new Color(0.72f, 0.95f, 1.0f, 0.34f),
            EmissionEnabled = true,
            Emission = new Color(0.62f, 0.93f, 1.0f),
            EmissionEnergyMultiplier = 2.6f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        var groundRingMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Mix,
            AlbedoColor = new Color(0.85f, 0.97f, 1.0f, 0.82f),
            EmissionEnabled = true,
            Emission = new Color(0.68f, 0.95f, 1.0f),
            EmissionEnergyMultiplier = 3.8f,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        var flashCore = new MeshInstance3D
        {
            Name = "ShockwaveFlashCore",
            Mesh = _flashSphereMesh,
            MaterialOverride = flashCoreMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = origin,
            Scale = Vector3.One * 0.65f
        };
        _vfxContainer.AddChild(flashCore);

        var waveDome = new MeshInstance3D
        {
            Name = "ShockwavePressureDome",
            Mesh = _waveDomeMesh,
            MaterialOverride = waveDomeMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = origin,
            Scale = Vector3.One * 0.40f
        };
        _vfxContainer.AddChild(waveDome);

        var groundRing = new MeshInstance3D
        {
            Name = "ShockwaveGroundRing",
            Mesh = _groundRingMesh,
            MaterialOverride = groundRingMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = new Vector3(origin.X, MathF.Max(0.06f, origin.Y * 0.25f), origin.Z),
            Scale = new Vector3(0.55f, 0.14f, 0.55f)
        };
        _vfxContainer.AddChild(groundRing);

        var flashLight = new OmniLight3D
        {
            LightColor = new Color(0.84f, 0.96f, 1.0f),
            OmniRange = 22.0f,
            OmniAttenuation = 1.25f,
            LightEnergy = 15.0f,
            ShadowEnabled = false,
            Position = origin + Vector3.Up * 0.35f
        };
        _vfxContainer.AddChild(flashLight);

        _activeFlashes.Add(new ActiveShockwaveVfx
        {
            Origin = origin,
            Age = 0f,
            MaxAge = ShockwaveGrenadeMath.WaveExpandDurationSec + 0.06f,
            FlashCore = flashCore,
            FlashCoreMat = flashCoreMat,
            WaveDome = waveDome,
            WaveDomeMat = waveDomeMat,
            GroundRing = groundRing,
            GroundRingMat = groundRingMat,
            FlashLight = flashLight
        });
    }

    private void UpdateActiveFlashes(float dt)
    {
        for (int i = _activeFlashes.Count - 1; i >= 0; i--)
        {
            ActiveShockwaveVfx v = _activeFlashes[i];
            v.Age += dt;
            if (v.Age >= v.MaxAge)
            {
                FreeFlashVfx(v);
                _activeFlashes.RemoveAt(i);
                continue;
            }

            // 1. Crisp blinding flash core (0.16s snap peak -> clean disappearance, ZERO smoke!)
            float flashU = Math.Clamp(v.Age / ShockwaveGrenadeMath.FlashDurationSec, 0f, 1f);
            if (flashU < 1f)
            {
                float flashR = Mathf.Lerp(0.65f, 3.20f, 1.0f - (1.0f - flashU) * (1.0f - flashU));
                float flashAlpha = MathF.Pow(1.0f - flashU, 1.6f) * 0.96f;
                v.FlashCore.Visible = true;
                v.FlashCore.Scale = Vector3.One * flashR;
                v.FlashCoreMat.AlbedoColor = new Color(0.96f, 0.99f, 1.0f, flashAlpha);
                v.FlashCoreMat.EmissionEnergyMultiplier = 6.5f * (1.0f - flashU);
            }
            else
            {
                v.FlashCore.Visible = false;
            }

            // 2. Fast supersonic 3D translucent shockwave pressure dome (0.35m -> 10.6m in 0.28s)
            float waveU = Math.Clamp(v.Age / ShockwaveGrenadeMath.WaveExpandDurationSec, 0f, 1f);
            float waveR = ShockwaveGrenadeMath.EvaluateWaveRadius(v.Age);
            float waveAlpha = MathF.Pow(1.0f - waveU, 1.45f) * 0.36f;
            v.WaveDome.Scale = Vector3.One * waveR;
            v.WaveDomeMat.AlbedoColor = new Color(0.72f, 0.95f, 1.0f, waveAlpha);
            v.WaveDomeMat.EmissionEnergyMultiplier = 2.6f * (1.0f - waveU);

            // 3. Razor-sharp ground pressure wave ring racing outward
            float ringR = waveR * 1.12f;
            float ringAlpha = MathF.Pow(1.0f - waveU, 1.25f) * 0.85f;
            v.GroundRing.Scale = new Vector3(ringR, 0.14f, ringR);
            v.GroundRingMat.AlbedoColor = new Color(0.85f, 0.97f, 1.0f, ringAlpha);
            v.GroundRingMat.EmissionEnergyMultiplier = 3.8f * (1.0f - waveU);

            // 4. Crisp blinding flash point-light pulse
            float lightFade = MathF.Pow(Math.Clamp(1.0f - v.Age / 0.19f, 0f, 1f), 1.8f);
            v.FlashLight.LightEnergy = 15.0f * lightFade;
        }
    }

    private static void FreeFlashVfx(ActiveShockwaveVfx v)
    {
        if (GodotObject.IsInstanceValid(v.FlashCore)) v.FlashCore.QueueFree();
        if (GodotObject.IsInstanceValid(v.WaveDome)) v.WaveDome.QueueFree();
        if (GodotObject.IsInstanceValid(v.GroundRing)) v.GroundRing.QueueFree();
        if (GodotObject.IsInstanceValid(v.FlashLight)) v.FlashLight.QueueFree();
    }

    private void DrawThrowPreviewArc(Vector3 origin, Vector3 target, Vector3 normal, bool shortLob)
    {
        _gizmo.Clear();

        Color arcCol = new(0.82f, 0.96f, 1.0f, 0.92f);
        Color ringCol = new(0.45f, 0.92f, 1.0f, 0.94f);
        Color pushCol = new(0.60f, 0.94f, 1.0f, 0.34f);

        NumVec3 velNum = DynamiteThrowMath.SolveBallisticThrow(ToNum(origin), ToNum(target), shortLob, out float flightSec);
        const int segs = 20;
        Vector3 prev = origin;
        for (int i = 1; i <= segs; i++)
        {
            float t = (i / (float)segs) * flightSec;
            Vector3 p = ToGd(DynamiteThrowMath.SampleArcPoint(ToNum(origin), velNum, t));
            if ((i & 1) == 1)
                _gizmo.AddLine(prev, p, arcCol);
            prev = p;
        }

        float pulse = 0.85f + 0.15f * MathF.Sin(_pulseTime * 9.0f);
        _gizmo.AddRing(target, normal, 0.46f * pulse, 20, ringCol, 0.04f);
        _gizmo.AddRing(target, normal, ShockwaveGrenadeMath.StructuralBreakRadiusMeters, 32, pushCol, 0.03f);
        _gizmo.Commit();
    }

    private void OnAntimatterTriggered(Vector3 origin, float radiusMeters)
    {
        PruneGrenades();
        float rSq = (radiusMeters + 0.45f) * (radiusMeters + 0.45f);
        for (int i = 0; i < _grenades.Count; i++)
        {
            ShockwaveGrenadeBody g = _grenades[i];
            if (GodotObject.IsInstanceValid(g) && g.IsActiveInWorld && g.GlobalPosition.DistanceSquaredTo(origin) <= rSq)
                g.AnnihilateSilently();
        }
    }

    private void PruneGrenades()
    {
        for (int i = _grenades.Count - 1; i >= 0; i--)
        {
            if (!GodotObject.IsInstanceValid(_grenades[i]) || _grenades[i].IsQueuedForDeletion())
                _grenades.RemoveAt(i);
        }
    }

    private void EnforceLiveCap()
    {
        int live = 0;
        for (int i = 0; i < _grenades.Count; i++)
        {
            if (_grenades[i].IsActiveInWorld) live++;
        }
        if (live < MaxLiveGrenades) return;

        for (int i = 0; i < _grenades.Count && live >= MaxLiveGrenades; i++)
        {
            if (_grenades[i].IsActiveInWorld)
            {
                _grenades[i].AnnihilateSilently();
                live--;
            }
        }
    }

    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
}
