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
/// Dual-Mode Gravity Well tool (Lift vs Crush):
/// - Left-Click: deploy a lingering 5.4s Gravity Well (r = 7.8m, up to 3 active).
/// - Right-Click: toggle between LIFT (Cyan Anti-Gravity Vortex — rips roofs/debris upward into a swirling
///   zero-G cluster, then drops everything crashing back down when it expires!) and CRUSH (Crimson-Violet
///   Hyper-Gravity — pancakes standing buildings &amp; roofs straight downward into compressed rubble!).
/// </summary>
public partial class GravityWellTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.GravityWell;

    private const string GravityFieldShaderCode = @"
shader_type spatial;
render_mode unshaded, blend_add, depth_draw_never, cull_disabled;

uniform vec3 field_color : source_color = vec3(0.14, 0.92, 1.0);
uniform float time_sec = 0.0;
uniform float direction_sign = 1.0; // +1 = Lift (upward), -1 = Crush (downward)
uniform float opacity = 0.45;

void fragment() {
    float ndv = abs(dot(normalize(NORMAL), normalize(VIEW)));
    float rim = pow(clamp(1.0 - ndv, 0.0, 1.0), 2.1);
    float band = 0.5 + 0.5 * sin(UV.y * 28.0 - time_sec * 8.0 * direction_sign);
    float pulse = pow(band, 3.0);
    float edgeFade = smoothstep(0.0, 0.14, UV.y) * smoothstep(1.0, 0.80, UV.y);
    float alpha = (rim * 0.65 + pulse * 0.45) * edgeFade * opacity;
    ALBEDO = field_color * (1.2 + pulse * 1.4);
    ALPHA = clamp(alpha, 0.0, 0.72);
}
";

    private sealed class ActiveWell
    {
        public Node3D Root = null!;
        public Vector3 Center;
        public GravityWellMode Mode;
        public float Radius;
        public float AgeSec;
        public float DurationSec;
        public float BornSimTime;
        public float PulseAccum;
        public int PulseStep;
        public ShaderMaterial FieldMat = null!;
        public MeshInstance3D CoreOrb = null!;
        public MeshInstance3D[] Rings = [];
        public OmniLight3D Light = null!;
        public CpuParticles3D FluxParticles = null!;
    }

    private static Shader? _sharedFieldShader;

    private GizmoCanvas _gizmo = null!;
    private Node3D _wellsContainer = null!;
    private readonly List<ActiveWell> _wells = new(4);

    private bool _isActive;
    private GravityWellMode _mode = GravityWellMode.Lift;
    private float _simClock;
    private float _pulseTime;

    private bool _scriptedAimActive;
    private Vector3 _scriptedAimTarget;
    private GravityWellMode _scriptedAimMode;

    public bool IsScriptedOverride => _scriptedAimActive;
    public GravityWellMode ActiveMode => _mode;

    public override void _Ready()
    {
        Name = "GravityWellTool";
        _gizmo = new GizmoCanvas("GravityWellGizmo");
        AddChild(_gizmo.Instance);

        _wellsContainer = new Node3D { Name = "ActiveGravityWells" };
        AddChild(_wellsContainer);
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind?.IsRewinding ?? false)
        {
            float mult = (rewind as DestructionSandbox.Rewind.TimeRewindEngine)?.RewindSpeedMultiplier ?? 1.8f;
            _simClock = MathF.Max(0f, _simClock - dt * mult);
            SyncRewindCleanup(_simClock);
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
    }

    public void ClearAllWells()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        for (int i = 0; i < _wells.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_wells[i].Root))
                _wells[i].Root.QueueFree();
        }
        _wells.Clear();
    }

    public void SetMode(GravityWellMode mode)
    {
        _mode = mode;
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Right)
            {
                _mode = _mode == GravityWellMode.Lift ? GravityWellMode.Crush : GravityWellMode.Lift;
                SandboxServices.Instance?.NotifyStatusToast(
                    _mode == GravityWellMode.Lift
                        ? "Gravity Well Mode: LIFT (Anti-Gravity Vortex)"
                        : "Gravity Well Mode: CRUSH (Hyper-Gravity Pancaker)");
                SandboxServices.Instance?.Audio?.PlayUiClick(_mode == GravityWellMode.Lift ? 1.42f : 0.78f);
                GetViewport().SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 aimPos, out _, out _))
                {
                    SpawnGravityWell(aimPos, _mode);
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
            DrawTargetGizmo(_scriptedAimTarget, _scriptedAimMode);
            return;
        }

        bool suppressHover = SandboxServices.Instance?.SuppressToolHoverPreviews ?? false;
        if (pointerOverUi || suppressHover)
        {
            _gizmo.Clear();
            return;
        }

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (!ToolRaycastUtil.TryAimWorldPoint(camera, mousePos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out _, out _))
        {
            _gizmo.Clear();
            return;
        }

        DrawTargetGizmo(aimPos, _mode);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    public void TickActiveWells(float dt)
    {
        float simDt = MathF.Min(dt, 1.0f / 24.0f);
        _pulseTime += simDt;

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        for (int i = _wells.Count - 1; i >= 0; i--)
        {
            ActiveWell w = _wells[i];
            w.AgeSec += simDt;
            w.PulseAccum += simDt;

            float lifeU = Math.Clamp(w.AgeSec / w.DurationSec, 0f, 1f);
            float fadeIn = Math.Clamp(w.AgeSec / 0.25f, 0f, 1f);
            float fadeOut = Math.Clamp((1.0f - lifeU) / 0.18f, 0f, 1f);
            float envelope = fadeIn * fadeOut;

            bool isCrush = w.Mode == GravityWellMode.Crush;
            bool pulseNow = w.PulseAccum >= 0.28f && lifeU < 0.85f;
            if (pulseNow)
            {
                w.PulseAccum = 0f;
                w.PulseStep++;
            }

            // 1. Accelerate dynamic voxel islands & periodically shear/crush standing structures!
            if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
            {
                voxel.ApplyGravityWellTick(
                    w.Center,
                    w.Radius,
                    isCrush,
                    simDt,
                    pulseNow,
                    w.PulseStep * 131 + (int)(w.BornSimTime * 50f),
                    out _);
            }

            // 2. Also affect interactive RigidBody3D props inside the field
            ApplyToPropsInWell(w, simDt);

            if (pulseNow && isCrush)
                SandboxServices.Instance?.Camera?.AddTrauma(0.16f);

            // 3. Animate 3D holographic gravity field, orbiting core rings & directional flux waves
            w.FieldMat.SetShaderParameter("time_sec", w.AgeSec);
            w.FieldMat.SetShaderParameter("opacity", 0.46f * envelope);
            w.Light.LightEnergy = (isCrush ? 18f : 14f) * envelope;

            float corePulse = 1.0f + 0.14f * MathF.Sin(w.AgeSec * (isCrush ? 11f : 7f));
            w.CoreOrb.Scale = Vector3.One * (0.68f * corePulse * envelope);
            w.CoreOrb.Position = new Vector3(0f, isCrush ? 1.8f + 0.3f * MathF.Sin(w.AgeSec * 8f) : 2.8f + 0.45f * MathF.Sin(w.AgeSec * 4.5f), 0f);

            for (int r = 0; r < w.Rings.Length; r++)
            {
                float phase = (w.AgeSec * (isCrush ? 1.15f : 0.85f) + r / (float)w.Rings.Length) % 1.0f;
                float yPos = isCrush ? Mathf.Lerp(7.8f, 0.25f, phase) : Mathf.Lerp(0.35f, 7.8f, phase);
                float radScale = isCrush
                    ? Mathf.Lerp(w.Radius * 0.96f, w.Radius * 0.48f, phase)
                    : Mathf.Lerp(w.Radius * 0.62f, w.Radius * 0.98f, phase);
                w.Rings[r].Position = new Vector3(0f, yPos, 0f);
                w.Rings[r].Scale = new Vector3(radScale, 0.08f, radScale) * MathF.Max(0.05f, envelope);
                w.Rings[r].Rotation = new Vector3(0f, w.AgeSec * (isCrush ? -2.2f : 2.6f) + r * 1.1f, 0f);
            }

            w.FluxParticles.Emitting = lifeU < 0.88f;

            if (w.AgeSec >= w.DurationSec)
            {
                if (GodotObject.IsInstanceValid(w.Root))
                    w.Root.QueueFree();
                _wells.RemoveAt(i);
            }
        }
    }

    // =========================================================================
    // Public / Scripted Showcase API
    // =========================================================================

    public void SetScriptedAimPreview(Vector3 targetPos, GravityWellMode mode)
    {
        _scriptedAimActive = true;
        _scriptedAimTarget = targetPos;
        _scriptedAimMode = mode;
        _mode = mode;
        DrawTargetGizmo(targetPos, mode);
    }

    public void ClearScriptedAimPreview()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public void SpawnGravityWell(
        Vector3 worldPos,
        GravityWellMode mode,
        float customDurationSec = GravityWellMath.DurationSec,
        float customRadius = GravityWellMath.FieldRadiusMeters)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        while (_wells.Count >= GravityWellMath.MaxConcurrentWells)
        {
            if (GodotObject.IsInstanceValid(_wells[0].Root))
                _wells[0].Root.QueueFree();
            _wells.RemoveAt(0);
        }

        _sharedFieldShader ??= new Shader { Code = GravityFieldShaderCode };

        bool isCrush = mode == GravityWellMode.Crush;
        Color primary = isCrush ? new Color(0.95f, 0.14f, 0.42f) : new Color(0.10f, 0.90f, 1.00f);
        Vector3 colVec = isCrush ? new Vector3(0.96f, 0.16f, 0.44f) : new Vector3(0.12f, 0.92f, 1.00f);

        Vector3 center = new(worldPos.X, MathF.Max(0.15f, worldPos.Y), worldPos.Z);
        var root = new Node3D { Name = isCrush ? "GravityWellCrush" : "GravityWellLift", Position = center };
        _wellsContainer.AddChild(root);

        var fieldMat = new ShaderMaterial { Shader = _sharedFieldShader };
        fieldMat.SetShaderParameter("field_color", colVec);
        fieldMat.SetShaderParameter("direction_sign", isCrush ? -1.0f : 1.0f);
        fieldMat.SetShaderParameter("opacity", 0.42f);

        // Tall luminous lensing cylinder wrapping the gravity zone
        root.AddChild(new MeshInstance3D
        {
            Name = "GravityFieldCylinder",
            Mesh = new CylinderMesh
            {
                TopRadius = customRadius,
                BottomRadius = customRadius,
                Height = 8.4f,
                RadialSegments = 28,
                CapTop = false,
                CapBottom = false
            },
            MaterialOverride = fieldMat,
            Position = new Vector3(0f, 4.1f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });

        // Glowing central graviton orb
        var coreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = isCrush ? new Color(0.12f, 0.02f, 0.08f) : new Color(0.82f, 0.98f, 1.0f),
            EmissionEnabled = true,
            Emission = primary,
            EmissionEnergyMultiplier = isCrush ? 4.8f : 5.5f
        };
        var coreOrb = new MeshInstance3D
        {
            Name = "GravitonCore",
            Mesh = new SphereMesh { Radius = 1.0f, Height = 2.0f, RadialSegments = 16, Rings = 10 },
            MaterialOverride = coreMat,
            Position = new Vector3(0f, 2.4f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        root.AddChild(coreOrb);

        // 3 animated horizontal flux rings traveling UP (Lift) or slamming DOWN (Crush)
        var ringMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoColor = new Color(primary.R, primary.G, primary.B, 0.65f),
            EmissionEnabled = true,
            Emission = primary,
            EmissionEnergyMultiplier = 3.2f
        };
        var ringMesh = new TorusMesh { InnerRadius = 0.93f, OuterRadius = 1.0f, Rings = 28, RingSegments = 8 };
        var rings = new MeshInstance3D[3];
        for (int r = 0; r < 3; r++)
        {
            rings[r] = new MeshInstance3D
            {
                Name = $"GravityFluxRing_{r}",
                Mesh = ringMesh,
                MaterialOverride = ringMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            root.AddChild(rings[r]);
        }

        // Dynamic light bathing nearby structures in cyan Lift or crimson Crush glow
        var light = new OmniLight3D
        {
            Name = "GravityWellLight",
            LightColor = primary,
            OmniRange = customRadius * 2.2f,
            OmniAttenuation = 1.15f,
            LightEnergy = 16f,
            ShadowEnabled = false,
            Position = new Vector3(0f, 3.0f, 0f)
        };
        root.AddChild(light);

        // Directional flux streak particles (soaring upward in Lift, slamming straight down in Crush!)
        var pMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            EmissionEnabled = true,
            Emission = primary,
            EmissionEnergyMultiplier = 3.5f
        };
        var pGrad = new Gradient();
        pGrad.SetOffset(0, 0.0f);
        pGrad.SetColor(0, new Color(1.0f, 1.0f, 1.0f, 0.92f));
        pGrad.SetOffset(1, 1.0f);
        pGrad.SetColor(1, new Color(primary.R, primary.G, primary.B, 0.0f));

        var fluxParticles = new CpuParticles3D
        {
            Name = "GravityFluxParticles",
            Amount = 140,
            Lifetime = 1.25f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.08f, 0.55f, 0.08f), Material = pMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(customRadius * 0.78f, 0.5f, customRadius * 0.78f),
            Direction = isCrush ? Vector3.Down : Vector3.Up,
            Spread = 10f,
            Gravity = isCrush ? new Vector3(0f, -14.0f, 0f) : new Vector3(0f, 6.5f, 0f),
            InitialVelocityMin = isCrush ? 6.0f : 3.5f,
            InitialVelocityMax = isCrush ? 13.0f : 8.5f,
            ColorRamp = pGrad,
            Position = new Vector3(0f, isCrush ? 7.6f : 0.4f, 0f)
        };
        root.AddChild(fluxParticles);

        _wells.Add(new ActiveWell
        {
            Root = root,
            Center = center,
            Mode = mode,
            Radius = customRadius,
            AgeSec = 0f,
            DurationSec = customDurationSec,
            BornSimTime = _simClock,
            PulseAccum = 0.24f, // Trigger initial pulse almost immediately!
            PulseStep = 0,
            FieldMat = fieldMat,
            CoreOrb = coreOrb,
            Rings = rings,
            Light = light,
            FluxParticles = fluxParticles
        });

        SandboxServices.Instance?.Camera?.AddTrauma(isCrush ? 0.35f : 0.18f);
        SandboxServices.Instance?.Audio?.PlayUiClick(isCrush ? 0.58f : 1.55f);
    }

    private void ApplyToPropsInWell(ActiveWell w, float dt)
    {
        PhysicsDirectSpaceState3D? space = GetWorld3D()?.DirectSpaceState;
        if (space == null) return;

        var query = new PhysicsShapeQueryParameters3D
        {
            Shape = new SphereShape3D { Radius = w.Radius },
            Transform = new Transform3D(Basis.Identity, w.Center + Vector3.Up * 2.5f),
            CollisionMask = PhysicsLayers.InteractiveProp,
            CollideWithBodies = true,
            CollideWithAreas = false
        };
        var hits = space.IntersectShape(query, maxResults: 32);
        NumVec3 centerNum = new(w.Center.X, w.Center.Y, w.Center.Z);
        for (int i = 0; i < hits.Count; i++)
        {
            if (!hits[i].ContainsKey("collider") || hits[i]["collider"].Obj is not RigidBody3D rb)
                continue;
            if (!GodotObject.IsInstanceValid(rb) || rb.Freeze || rb is VoxelIslandBody)
                continue;

            Vector3 p = rb.GlobalPosition;
            Vector3 v = rb.LinearVelocity;
            NumVec3 a = GravityWellMath.ComputeFieldAcceleration(
                centerNum, new NumVec3(p.X, p.Y, p.Z), new NumVec3(v.X, v.Y, v.Z), w.Mode, w.Radius);
            if (a.LengthSquared() > 1e-4f)
            {
                rb.Sleeping = false;
                rb.LinearVelocity += new Vector3(a.X, a.Y, a.Z) * dt;
            }
        }
    }

    private void DrawTargetGizmo(Vector3 target, GravityWellMode mode)
    {
        _gizmo.Clear();
        bool isCrush = mode == GravityWellMode.Crush;
        float pulse = 0.90f + 0.10f * MathF.Sin(_pulseTime * 7.5f);
        Color mainCol = isCrush ? new Color(0.98f, 0.22f, 0.48f, 0.95f) : new Color(0.14f, 0.94f, 1.00f, 0.95f);
        Color outerCol = isCrush ? new Color(0.95f, 0.14f, 0.42f, 0.42f) : new Color(0.10f, 0.88f, 1.00f, 0.42f);

        _gizmo.AddRing(target, Vector3.Up, 0.95f * pulse, 24, mainCol, 0.06f);
        _gizmo.AddRing(target, Vector3.Up, GravityWellMath.FieldRadiusMeters, 48, outerCol, 0.05f);

        // Directional arrow ticks (pointing UP for Lift, pointing DOWN for Crush!)
        float arrowY0 = isCrush ? 4.8f : 0.4f;
        float arrowY1 = isCrush ? 0.4f : 4.8f;
        _gizmo.AddLine(target + new Vector3(0f, arrowY0, 0f), target + new Vector3(0f, arrowY1, 0f), mainCol);
        float tipY = isCrush ? 1.15f : 4.05f;
        _gizmo.AddLine(target + new Vector3(0f, arrowY1, 0f), target + new Vector3(0.55f, tipY, 0f), mainCol);
        _gizmo.AddLine(target + new Vector3(0f, arrowY1, 0f), target + new Vector3(-0.55f, tipY, 0f), mainCol);

        _gizmo.Commit();
    }

    private void SyncRewindCleanup(float cursorSimTime)
    {
        for (int i = _wells.Count - 1; i >= 0; i--)
        {
            if (cursorSimTime < _wells[i].BornSimTime - 0.02f)
            {
                if (GodotObject.IsInstanceValid(_wells[i].Root))
                    _wells[i].Root.QueueFree();
                _wells.RemoveAt(i);
            }
        }
    }
}
