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
        public ShaderMaterial FlashCoreMat = null!;
        public MeshInstance3D FlashHalo = null!;
        public ShaderMaterial FlashHaloMat = null!;
        public MeshInstance3D FlashStarX = null!;
        public MeshInstance3D FlashStarZ = null!;
        public MeshInstance3D FlashStarY = null!;
        public StandardMaterial3D FlashStarMat = null!;
        public OmniLight3D FlashLight = null!;
    }

    private const string GaussianFlashShaderCode = @"
shader_type spatial;
render_mode unshaded, blend_add, depth_draw_never, cull_back;

uniform vec3 flash_color : source_color = vec3(1.0, 0.99, 0.97);
uniform float intensity = 16.0;
uniform float falloff_power = 4.2;

void fragment() {
    float ndv = clamp(dot(normalize(NORMAL), normalize(VIEW)), 0.0, 1.0);
    // Smooth Gaussian-like optical falloff that reaches exact 0.0 well before the sphere silhouette -> ZERO circle edge!
    float g = pow(ndv, falloff_power) * smoothstep(0.08, 0.45, ndv);
    ALBEDO = flash_color * (intensity * g);
    ALPHA = clamp(g, 0.0, 1.0);
}
";

    private GizmoCanvas _gizmo = null!;
    private Node3D _grenadesContainer = null!;
    private Node3D _vfxContainer = null!;
    private readonly List<ShockwaveGrenadeBody> _grenades = new(MaxLiveGrenades);
    private readonly List<ActiveShockwaveVfx> _activeFlashes = new(8);
    private readonly Random _rng = new();

    private SphereMesh _flashSphereMesh = null!;
    private SphereMesh _flashStarMesh = null!;
    private Shader _gaussianFlashShader = null!;

    private bool _isActive;
    private int _fusePresetIndex;
    private static readonly float[] FusePresetsSec = [1.60f, 2.40f, 0.95f];
    private static readonly string[] FusePresetLabels = ["1.6s Standard Fuse", "2.4s Long Fuse", "0.95s Short Fuse"];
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

        _flashSphereMesh = new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 24, Rings = 14 };
        _flashStarMesh = new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 12, Rings = 8 };
        _gaussianFlashShader = new Shader { Code = GaussianFlashShaderCode };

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
                _fusePresetIndex = (_fusePresetIndex + 1) % FusePresetsSec.Length;
                SandboxServices.Instance?.NotifyStatusToast($"Shockwave Grenade: {FusePresetLabels[_fusePresetIndex]}");
                SandboxServices.Instance?.Audio?.PlayUiClick(1.25f + 0.14f * _fusePresetIndex);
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
                // Always a timed bomb! LMB = standard throw, RMB = gentle close lob
                bool shortLob = mb.ButtonIndex == MouseButton.Right;
                float fuseSec = FusePresetsSec[_fusePresetIndex];
                if (TryThrowAtCursor(camera, mb.Position, impactDetonate: false, shortLob: shortLob, fuseDurationSec: fuseSec) != null)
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
            DrawThrowPreviewArc(_scriptedAimOrigin, _scriptedAimTarget, _scriptedAimNormal, shortLob: false);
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
        Vector3 origin = ToGd(DynamiteThrowMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), shortLob: false));
        DrawThrowPreviewArc(origin, target, aimNormal, shortLob: false);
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
        bool shortLob = false,
        float fuseDurationSec = ShockwaveGrenadeMath.DefaultFuseDurationSec)
    {
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out Vector3 aimNormal, out _))
            return null;

        Vector3 target = aimPos + aimNormal * 0.18f;
        Vector3 origin = ToGd(DynamiteThrowMath.ComputeThrowOrigin(ToNum(target), ToNum(camera.GlobalPosition), shortLob));
        return ThrowShockwaveGrenade(origin, target, impactDetonate: false, shortLob: shortLob, fuseDurationSec: fuseDurationSec);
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
        Vector3 spin = throwRight * (shortLob ? 4.2f : 7.0f)
            + new Vector3(0f, ((float)_rng.NextDouble() * 2f - 1f) * 2.2f, 0f);

        int bodyId = PropPhysicsUtil.AllocatePropBodyId();
        var grenade = new ShockwaveGrenadeBody();
        _grenadesContainer.AddChild(grenade);
        grenade.Initialize(
            bodyId,
            origin,
            vel,
            spin,
            _simClock,
            impactDetonate: false,
            ExecuteShockwaveFlashAt,
            fuseDurationSec);
        _grenades.Add(grenade);

        SandboxServices.Instance?.Audio?.PlayUiClick(shortLob ? 1.48f : 1.32f);
        return grenade;
    }

    // =========================================================================
    // Pure-Kinetic Zero-Smoke Concussion Execution + True Gaussian Flash VFX
    // =========================================================================

    /// <summary>
    /// Fires the timed zero-smoke Shockwave Grenade flash at <paramref name="origin"/>:
    /// 1) Fractures &amp; pushes nearby voxels/slabs cleanly outward via ApplyShockwaveImpulse (zero smoke/fire/soot!),
    /// 2) Pushes nearby RigidBody3D props/anvils/grenades outward with controlled force,
    /// 3) Pushes water pools outward &amp; triggers nearby force-sensitive C4 charges,
    /// 4) Spawns a dazzling Gaussian optical FLASH (ZERO circular outline!) + 3D starburst streaks + 56-energy world flash light.
    /// </summary>
    public void ExecuteShockwaveFlashAt(Vector3 origin)
    {
        var services = SandboxServices.Instance;
        if (services?.TimeRewind?.IsRewinding ?? false)
            return;

        // 1. Pure-kinetic voxel shatter & controlled outward push of nearby chunks (ZERO smoke!)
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

        // 2. Push nearby interactive physics props / barrels / grenades cleanly outward (controlled speed!)
        PushAllNearbyPhysicsBodies(origin);

        // 3. Push water pools outward & trigger impact-sensitive C4 charges!
        services?.FluidWater?.ApplyBlastImpulse(new BlastEvent(
            ToNum(origin),
            ShockwaveGrenadeMath.ForcePushRadiusMeters * 0.75f,
            ShockwaveGrenadeMath.PeakLaunchSpeedMps * 1.15f,
            0f,
            0f));
        ToolController.Instance?.C4?.ApplyExternalForce(
            origin,
            ShockwaveGrenadeMath.ForcePushRadiusMeters * 0.65f,
            forceStrength: 185f);

        // 4. Dazzling zero-smoke Gaussian optical FLASH + 3D starburst flare + intense world flash light (ZERO circle!)
        SpawnFlashAndShockwaveVfx(origin);

        // 5. Snappy concussive audio crack + tight camera jolt
        services?.Camera?.AddTrauma(0.30f);
        services?.Audio?.PlayImpact(new ImpactAudioEvent("steel", ToNum(origin), 105f, true));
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
                continue; // VoxelIslandBody chunks were already pushed cleanly in ApplyShockwaveImpulse

            NumVec3 launch = ShockwaveGrenadeMath.ComputeOutwardLaunchVelocity(
                originNum,
                ToNum(rb.GlobalPosition),
                ShockwaveGrenadeMath.ForcePushRadiusMeters,
                ShockwaveGrenadeMath.PeakLaunchSpeedMps * 0.88f);
            if (launch.LengthSquared() <= 0.04f)
                continue;

            rb.Sleeping = false;
            Vector3 launchGd = ToGd(launch);
            rb.ApplyCentralImpulse(launchGd * rb.Mass);

            Vector3 radial = rb.GlobalPosition - origin;
            Vector3 spinAxis = Vector3.Up.Cross(radial.LengthSquared() > 1e-4f ? radial.Normalized() : Vector3.Right);
            if (spinAxis.LengthSquared() > 1e-4f)
                rb.ApplyTorqueImpulse(spinAxis.Normalized() * (rb.Mass * 1.45f));
        }
    }

    private void SpawnFlashAndShockwaveVfx(Vector3 origin)
    {
        Vector3 flashPos = origin + Vector3.Up * 0.42f;

        // 1. Gaussian pure-white blinding core flash (zero circular silhouette edge!)
        var flashCoreMat = new ShaderMaterial { Shader = _gaussianFlashShader };
        flashCoreMat.SetShaderParameter("flash_color", new Vector3(1.0f, 0.99f, 0.97f));
        flashCoreMat.SetShaderParameter("intensity", 24.0f);
        flashCoreMat.SetShaderParameter("falloff_power", 4.0f);

        // 2. Wide Gaussian optical flash bloom wash (fades smoothly to 0.0 well before edge — NO circle rim!)
        var flashHaloMat = new ShaderMaterial { Shader = _gaussianFlashShader };
        flashHaloMat.SetShaderParameter("flash_color", new Vector3(0.86f, 0.96f, 1.0f));
        flashHaloMat.SetShaderParameter("intensity", 6.5f);
        flashHaloMat.SetShaderParameter("falloff_power", 5.8f);

        // 3. Crisp 3D flashbang starburst lens-flare streaks
        var flashStarMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(1.0f, 1.0f, 1.0f, 0.96f),
            EmissionEnabled = true,
            Emission = new Color(0.96f, 0.99f, 1.0f),
            EmissionEnergyMultiplier = 20.0f,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        var flashCore = new MeshInstance3D
        {
            Name = "ShockwaveFlashCore",
            Mesh = _flashSphereMesh,
            MaterialOverride = flashCoreMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = flashPos,
            Scale = Vector3.One * 2.2f
        };
        _vfxContainer.AddChild(flashCore);

        var flashHalo = new MeshInstance3D
        {
            Name = "ShockwaveFlashHalo",
            Mesh = _flashSphereMesh,
            MaterialOverride = flashHaloMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = flashPos,
            Scale = Vector3.One * 5.2f
        };
        _vfxContainer.AddChild(flashHalo);

        var flashStarX = new MeshInstance3D
        {
            Name = "ShockwaveFlashStarX",
            Mesh = _flashStarMesh,
            MaterialOverride = flashStarMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = flashPos,
            RotationDegrees = new Vector3(0f, 35f, 0f),
            Scale = new Vector3(7.4f, 0.24f, 0.24f)
        };
        _vfxContainer.AddChild(flashStarX);

        var flashStarZ = new MeshInstance3D
        {
            Name = "ShockwaveFlashStarZ",
            Mesh = _flashStarMesh,
            MaterialOverride = flashStarMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = flashPos,
            RotationDegrees = new Vector3(0f, 35f, 0f),
            Scale = new Vector3(0.24f, 0.24f, 7.4f)
        };
        _vfxContainer.AddChild(flashStarZ);

        var flashStarY = new MeshInstance3D
        {
            Name = "ShockwaveFlashStarY",
            Mesh = _flashStarMesh,
            MaterialOverride = flashStarMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Position = flashPos,
            Scale = new Vector3(0.22f, 5.6f, 0.22f)
        };
        _vfxContainer.AddChild(flashStarY);

        // 4. Blinding pure-white flash OmniLight washing all surrounding walls & ground in crisp flash illumination!
        var flashLight = new OmniLight3D
        {
            LightColor = new Color(0.97f, 0.99f, 1.0f),
            OmniRange = 32.0f,
            OmniAttenuation = 0.85f,
            LightEnergy = 58.0f,
            ShadowEnabled = false,
            Position = origin + Vector3.Up * 1.15f
        };
        _vfxContainer.AddChild(flashLight);

        _activeFlashes.Add(new ActiveShockwaveVfx
        {
            Origin = origin,
            Age = 0f,
            MaxAge = ShockwaveGrenadeMath.FlashDurationSec + 0.04f,
            FlashCore = flashCore,
            FlashCoreMat = flashCoreMat,
            FlashHalo = flashHalo,
            FlashHaloMat = flashHaloMat,
            FlashStarX = flashStarX,
            FlashStarZ = flashStarZ,
            FlashStarY = flashStarY,
            FlashStarMat = flashStarMat,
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

            float u = Math.Clamp(v.Age / ShockwaveGrenadeMath.FlashDurationSec, 0f, 1f);
            float easeOut = 1.0f - (1.0f - u) * (1.0f - u);
            float inv = 1.0f - u;

            // 1. Gaussian pure-white incandescent core flash (blinding center bloom, ZERO circular edge!)
            float coreR = Mathf.Lerp(2.20f, 4.80f, easeOut);
            float coreFade = MathF.Pow(inv, 1.50f);
            v.FlashCore.Scale = Vector3.One * coreR;
            v.FlashCoreMat.SetShaderParameter("intensity", 24.0f * coreFade);

            // 2. Wide Gaussian soft flash glow wash (zero hard edge — pure optical flash light!)
            float haloR = Mathf.Lerp(5.20f, 9.60f, easeOut);
            float haloFade = MathF.Pow(inv, 1.85f);
            v.FlashHalo.Scale = Vector3.One * haloR;
            v.FlashHaloMat.SetShaderParameter("intensity", 6.5f * haloFade);

            // 3. Crisp 3D starburst flash flare streaks snapping wide then vanishing fast
            float starU = Math.Clamp(v.Age / 0.24f, 0f, 1f);
            if (starU < 1f)
            {
                float starInv = 1.0f - starU;
                float spikeLen = Mathf.Lerp(6.8f, 10.2f, 1.0f - starInv * starInv) * (0.20f + 0.80f * starInv);
                float spikeThin = Mathf.Lerp(0.30f, 0.04f, starU);
                float starFade = MathF.Pow(starInv, 1.35f);

                v.FlashStarX.Visible = true;
                v.FlashStarZ.Visible = true;
                v.FlashStarY.Visible = true;
                v.FlashStarX.Scale = new Vector3(spikeLen, spikeThin, spikeThin);
                v.FlashStarZ.Scale = new Vector3(spikeThin, spikeThin, spikeLen);
                v.FlashStarY.Scale = new Vector3(spikeThin, spikeLen * 0.76f, spikeThin);
                v.FlashStarMat.AlbedoColor = new Color(1.0f, 1.0f, 1.0f, 0.96f * starFade);
                v.FlashStarMat.EmissionEnergyMultiplier = 20.0f * starFade;
            }
            else
            {
                v.FlashStarX.Visible = false;
                v.FlashStarZ.Visible = false;
                v.FlashStarY.Visible = false;
            }

            // 4. Intense world-lighting flash pulse
            float lightFade = MathF.Pow(Math.Clamp(1.0f - v.Age / 0.26f, 0f, 1f), 1.55f);
            v.FlashLight.LightEnergy = 58.0f * lightFade;
        }
    }

    private static void FreeFlashVfx(ActiveShockwaveVfx v)
    {
        if (GodotObject.IsInstanceValid(v.FlashCore)) v.FlashCore.QueueFree();
        if (GodotObject.IsInstanceValid(v.FlashHalo)) v.FlashHalo.QueueFree();
        if (GodotObject.IsInstanceValid(v.FlashStarX)) v.FlashStarX.QueueFree();
        if (GodotObject.IsInstanceValid(v.FlashStarZ)) v.FlashStarZ.QueueFree();
        if (GodotObject.IsInstanceValid(v.FlashStarY)) v.FlashStarY.QueueFree();
        if (GodotObject.IsInstanceValid(v.FlashLight)) v.FlashLight.QueueFree();
    }

    private void DrawThrowPreviewArc(Vector3 origin, Vector3 target, Vector3 normal, bool shortLob)
    {
        _gizmo.Clear();

        Color arcCol = new(0.86f, 0.97f, 1.0f, 0.92f);
        Color ringCol = new(0.50f, 0.93f, 1.0f, 0.94f);
        Color pushCol = new(0.65f, 0.95f, 1.0f, 0.30f);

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
        _gizmo.AddRing(target, normal, 0.44f * pulse, 20, ringCol, 0.04f);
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
