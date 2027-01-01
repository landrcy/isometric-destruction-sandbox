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
/// Sleek AAA Dual-Mode Gravity Well tool (inspired by Overwatch / Control ground-aperture VFX — zero bloated cylinders!):
/// - Left-Click: deploy a compact armored emitter pad + razor-thin ground aperture field (5.4s, r = 7.8m).
/// - Right-Click: toggle LIFT (Cyan 2× Anti-Gravity straight UP) vs CRUSH (Crimson 3× Gravity straight DOWN).
/// - Keeps 95% of the airspace crystal-clear with razor-thin vertical force threads &amp; subtle ground pressure/ripple rings.
/// </summary>
public partial class GravityWellTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.GravityWell;

    // Sleek flat ground-aperture shader matching ref_gravity_well_vfx:
    //  - LIFT: razor-thin glowing cyan outer ring + delicate hairline concentric outward ripples + whisper-soft inner tint
    //  - CRUSH: razor-thin glowing crimson outer ring + subtle darkened gravity-pressure shadow disc + faint stress cracks
    private const string GroundApertureShaderCode = @"
shader_type spatial;
render_mode unshaded, blend_mix, depth_draw_never, cull_disabled;

uniform vec3 ring_color : source_color = vec3(0.22, 0.86, 1.0);
uniform float is_crush = 0.0;
uniform float time_sec = 0.0;
uniform float envelope = 1.0;

float hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

void fragment() {
    vec2 p = UV * 2.0 - 1.0;
    float r = length(p);
    if (r > 1.0) discard;

    // Razor-sharp outer boundary ring (clean ~2.2% hairline edge!)
    float outerRing = smoothstep(0.955, 0.985, r) * (1.0 - smoothstep(0.990, 1.0, r));
    float outerHalo = exp(-pow((r - 0.978) / 0.045, 2.0)) * 0.42;

    // Delicate hairline concentric floor ripples (pulsing outward on LIFT, inward on CRUSH)
    float flow = is_crush > 0.5 ? (r * 22.0 + time_sec * 4.5) : (r * 22.0 - time_sec * 4.5);
    float rippleWave = pow(0.5 + 0.5 * sin(flow), 12.0) * smoothstep(0.10, 0.28, r) * (1.0 - smoothstep(0.84, 0.96, r));

    // Inner aperture shading
    if (is_crush > 0.5) {
        // CRUSH: subtle darkened gravity-well pressure shadow on the concrete floor + crisp crimson rim!
        float darkDisc = (1.0 - smoothstep(0.05, 0.98, r)) * 0.34 + smoothstep(0.65, 0.97, r) * 0.22;
        float ang = atan(p.y, p.x);
        float crackLine = pow(abs(sin(ang * 7.0 + sin(r * 14.0) * 1.4)), 28.0) * smoothstep(0.14, 0.55, r) * (1.0 - smoothstep(0.75, 0.95, r));
        vec3 baseCol = mix(vec3(0.06, 0.03, 0.04), ring_color * 1.65, clamp(outerRing + outerHalo * 0.75 + rippleWave * 0.55, 0.0, 1.0));
        float alpha = clamp((darkDisc + crackLine * 0.22 + outerRing * 0.92 + outerHalo * 0.45 + rippleWave * 0.26) * envelope, 0.0, 0.92);
        ALBEDO = baseCol;
        ALPHA = alpha;
    } else {
        // LIFT: ultra-clean cyan-white boundary ring + airy hairline concentric ripples + subtle glowing center pad halo!
        float centerGlow = exp(-r * 6.5) * 0.38;
        float softTint = (1.0 - r * r) * 0.07;
        float energy = outerRing * 1.35 + outerHalo * 0.55 + rippleWave * 0.40 + centerGlow;
        ALBEDO = mix(ring_color, vec3(0.86, 0.98, 1.0), clamp(outerRing * 0.7 + centerGlow * 0.5, 0.0, 0.85)) * 1.35;
        ALPHA = clamp((energy + softTint) * envelope, 0.0, 0.88);
    }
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
        public ShaderMaterial ApertureMat = null!;
        public MeshInstance3D EmitterCore = null!;
        public OmniLight3D Light = null!;
        public CpuParticles3D VerticalThreads = null!;
        public CpuParticles3D MicroMotes = null!;
    }

    private static Shader? _sharedApertureShader;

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

    public void SetMode(GravityWellMode mode) => _mode = mode;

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
                        ? "Gravity Well Mode: LIFT (2× Anti-Gravity UP)"
                        : "Gravity Well Mode: CRUSH (3× Gravity DOWN)");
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
            float fadeIn = Math.Clamp(w.AgeSec / 0.22f, 0f, 1f);
            float fadeOut = Math.Clamp((1.0f - lifeU) / 0.16f, 0f, 1f);
            float envelope = fadeIn * fadeOut;

            bool isCrush = w.Mode == GravityWellMode.Crush;
            bool pulseNow = w.PulseAccum >= 0.28f && lifeU < 0.85f;
            if (pulseNow)
            {
                w.PulseAccum = 0f;
                w.PulseStep++;
            }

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

            ApplyToPropsInWell(w, simDt);

            if (pulseNow && isCrush)
                SandboxServices.Instance?.Camera?.AddTrauma(0.14f);

            w.ApertureMat.SetShaderParameter("time_sec", w.AgeSec);
            w.ApertureMat.SetShaderParameter("envelope", envelope);
            w.Light.LightEnergy = (isCrush ? 8.5f : 7.0f) * envelope;

            float corePulse = 0.92f + 0.12f * MathF.Sin(w.AgeSec * (isCrush ? 10f : 6f));
            w.EmitterCore.Scale = new Vector3(corePulse, 1.0f, corePulse) * MathF.Max(0.05f, envelope);

            w.VerticalThreads.Emitting = lifeU < 0.88f;
            w.MicroMotes.Emitting = lifeU < 0.88f;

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

        _sharedApertureShader ??= new Shader { Code = GroundApertureShaderCode };

        bool isCrush = mode == GravityWellMode.Crush;
        Color primary = isCrush ? new Color(1.00f, 0.24f, 0.16f) : new Color(0.24f, 0.86f, 1.00f);
        Vector3 colVec = isCrush ? new Vector3(1.00f, 0.26f, 0.18f) : new Vector3(0.24f, 0.86f, 1.00f);

        Vector3 center = new(worldPos.X, 0.0f, worldPos.Z);
        var root = new Node3D { Name = isCrush ? "GravityWellCrush" : "GravityWellLift", Position = center };
        _wellsContainer.AddChild(root);

        // 1. Sleek Flat Ground Aperture Ring & Pressure Field (NO bloated cylinders or fat donuts!)
        var apertureMat = new ShaderMaterial { Shader = _sharedApertureShader };
        apertureMat.SetShaderParameter("ring_color", colVec);
        apertureMat.SetShaderParameter("is_crush", isCrush ? 1.0f : 0.0f);
        apertureMat.SetShaderParameter("envelope", 1.0f);

        root.AddChild(new MeshInstance3D
        {
            Name = "GroundApertureField",
            Mesh = new PlaneMesh { Size = new Vector2(customRadius * 2.0f, customRadius * 2.0f) },
            MaterialOverride = apertureMat,
            Position = new Vector3(0f, 0.045f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });

        // 2. Compact Armored Gravity Emitter Pad anchored flat on the ground (matching ref_gravity_well_vfx!)
        var padMetalMat = new StandardMaterial3D
        {
            AlbedoColor = isCrush ? new Color(0.24f, 0.12f, 0.12f) : new Color(0.14f, 0.22f, 0.26f),
            Metallic = 0.82f,
            Roughness = 0.30f
        };
        var coreGlowMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = isCrush ? new Color(1.0f, 0.65f, 0.35f) : new Color(0.84f, 0.98f, 1.0f),
            EmissionEnabled = true,
            Emission = primary,
            EmissionEnergyMultiplier = 3.8f
        };

        // Low-profile armored octagonal emitter base
        root.AddChild(new MeshInstance3D
        {
            Name = "EmitterBaseChassis",
            Mesh = new CylinderMesh { TopRadius = 0.42f, BottomRadius = 0.56f, Height = 0.14f, RadialSegments = 8 },
            MaterialOverride = padMetalMat,
            Position = new Vector3(0f, 0.07f, 0f)
        });
        // 4 subtle metallic stabilizer prongs around the emitter pad
        for (int p = 0; p < 4; p++)
        {
            float ang = p * Mathf.Pi * 0.5f + Mathf.Pi * 0.25f;
            root.AddChild(new MeshInstance3D
            {
                Name = $"EmitterProng_{p}",
                Mesh = new BoxMesh { Size = new Vector3(0.14f, 0.10f, 0.32f) },
                MaterialOverride = padMetalMat,
                Position = new Vector3(MathF.Sin(ang) * 0.52f, 0.05f, MathF.Cos(ang) * 0.52f),
                Rotation = new Vector3(0f, ang, 0f)
            });
        }
        // Recessed glowing lens core inside the emitter pad
        var emitterCore = new MeshInstance3D
        {
            Name = "EmitterCoreLens",
            Mesh = new CylinderMesh { TopRadius = 0.26f, BottomRadius = 0.28f, Height = 0.06f, RadialSegments = 16 },
            MaterialOverride = coreGlowMat,
            Position = new Vector3(0f, 0.14f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        root.AddChild(emitterCore);

        // 3. Subtle ground bounce light (no harsh neon blowout!)
        var light = new OmniLight3D
        {
            Name = "GravityWellLight",
            LightColor = primary,
            OmniRange = customRadius * 1.45f,
            OmniAttenuation = 1.4f,
            LightEnergy = 7.5f,
            ShadowEnabled = false,
            Position = new Vector3(0f, 0.65f, 0f)
        };
        root.AddChild(light);

        // 4. Sparse Gossamer-Thin Vertical Force Threads (0.03m thin — 95% clear airspace!)
        var threadMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            EmissionEnabled = true,
            Emission = primary,
            EmissionEnergyMultiplier = 2.6f
        };
        var threadGrad = new Gradient();
        threadGrad.SetOffset(0, 0.0f);
        threadGrad.SetColor(0, new Color(primary.R, primary.G, primary.B, 0.0f));
        threadGrad.SetOffset(1, 0.28f);
        threadGrad.SetColor(1, new Color(1.0f, 1.0f, 1.0f, 0.62f));
        threadGrad.AddPoint(1.0f, new Color(primary.R, primary.G, primary.B, 0.0f));

        var verticalThreads = new CpuParticles3D
        {
            Name = "GravityVerticalThreads",
            Amount = 64,
            Lifetime = 1.15f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.032f, 1.35f, 0.032f), Material = threadMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(customRadius * 0.72f, 0.35f, customRadius * 0.72f),
            Direction = isCrush ? Vector3.Down : Vector3.Up,
            Spread = 0f,
            Gravity = isCrush ? new Vector3(0f, -14.0f, 0f) : new Vector3(0f, 12.0f, 0f),
            InitialVelocityMin = isCrush ? 4.5f : 2.8f,
            InitialVelocityMax = isCrush ? 9.5f : 6.2f,
            ColorRamp = threadGrad,
            Position = new Vector3(0f, isCrush ? 6.8f : 0.45f, 0f)
        };
        root.AddChild(verticalThreads);

        // 5. Delicate Pinpoint Rising/Falling Energy Motes (tiny crisp sparks!)
        var moteMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            EmissionEnabled = true,
            Emission = primary,
            EmissionEnergyMultiplier = 3.2f
        };
        var microMotes = new CpuParticles3D
        {
            Name = "GravityMicroMotes",
            Amount = 48,
            Lifetime = 1.5f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.06f, 0.06f, 0.06f), Material = moteMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(customRadius * 0.70f, 0.4f, customRadius * 0.70f),
            Direction = isCrush ? Vector3.Down : Vector3.Up,
            Spread = 0f,
            Gravity = isCrush ? new Vector3(0f, -12.0f, 0f) : new Vector3(0f, 9.0f, 0f),
            InitialVelocityMin = 1.8f,
            InitialVelocityMax = 4.6f,
            ColorRamp = threadGrad,
            Position = new Vector3(0f, isCrush ? 6.2f : 0.35f, 0f)
        };
        root.AddChild(microMotes);

        _wells.Add(new ActiveWell
        {
            Root = root,
            Center = center,
            Mode = mode,
            Radius = customRadius,
            AgeSec = 0f,
            DurationSec = customDurationSec,
            BornSimTime = _simClock,
            PulseAccum = 0.24f,
            PulseStep = 0,
            ApertureMat = apertureMat,
            EmitterCore = emitterCore,
            Light = light,
            VerticalThreads = verticalThreads,
            MicroMotes = microMotes
        });

        SandboxServices.Instance?.Camera?.AddTrauma(isCrush ? 0.28f : 0.14f);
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
        float pulse = 0.94f + 0.06f * MathF.Sin(_pulseTime * 6.5f);
        Color mainCol = isCrush ? new Color(1.00f, 0.28f, 0.18f, 0.92f) : new Color(0.24f, 0.88f, 1.00f, 0.92f);
        Color outerCol = isCrush ? new Color(1.00f, 0.24f, 0.16f, 0.48f) : new Color(0.22f, 0.86f, 1.00f, 0.48f);

        _gizmo.AddRing(target, Vector3.Up, 0.56f * pulse, 24, mainCol, 0.04f);
        _gizmo.AddRing(target, Vector3.Up, GravityWellMath.FieldRadiusMeters, 56, outerCol, 0.035f);

        // Crisp minimal vertical direction indicator arrow
        float arrowY0 = isCrush ? 3.2f : 0.35f;
        float arrowY1 = isCrush ? 0.35f : 3.2f;
        _gizmo.AddLine(target + new Vector3(0f, arrowY0, 0f), target + new Vector3(0f, arrowY1, 0f), mainCol);
        float tipY = isCrush ? 0.90f : 2.65f;
        _gizmo.AddLine(target + new Vector3(0f, arrowY1, 0f), target + new Vector3(0.42f, tipY, 0f), mainCol);
        _gizmo.AddLine(target + new Vector3(0f, arrowY1, 0f), target + new Vector3(-0.42f, tipY, 0f), mainCol);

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
