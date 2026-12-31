using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using DestructionSandbox.VFX;
using DestructionSandbox.Voxel;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool [N]: Tactical Nuclear Warhead — calls in a sleek Mk-84/B61 tactical nuke from high altitude:
/// - Left-Click: drop Tactical Nuke on the targeted building/plaza (visible 0.92s streak with contrail!).
/// - Right-Click: toggle Surface Burst (deep crater + massive dust stem) vs Airburst (+3.2m wide flash sweep).
/// - Multi-stage detonation:
///    1) Blinding double thermal flash + instant inner core vaporization (5.4m),
///    2) Supersonic Mach-stem shockwave ring sweeping out to 23m — shattering structures &amp; triggering
///       progressive decay-fade-to-dust on fractured &amp; loose chunks inside 14.5m,
///    3) Progressive static thermal ash erosion flaking surviving scorched wall edges into drifting dust,
///    4) Towering 6-layer photorealistic boiling volumetric Mushroom Cloud with Wilson condensation skirts!
/// </summary>
public partial class NukeTool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.Nuke;

    private const float LaunchCooldownSec = 0.65f;
    private const int MaxConcurrentNukes = 4;

    private sealed class FallingWarhead
    {
        public Node3D Root = null!;
        public Vector3 StartPos;
        public Vector3 TargetPos;
        public Vector3 GroundZero;
        public float ElapsedSec;
        public float FlightDurationSec;
        public float BornSimTime;
        public CpuParticles3D Contrail = null!;
    }

    private sealed class ActiveNuclearEvent
    {
        public Vector3 GroundZero;
        public Vector3 BurstOrigin;
        public float BornSimTime;
        public float AgeSec;
        public int NextBandIndex;
        public float ErosionAccum;
        public int ErosionStep;
        public NukeMushroomCloudNode Cloud = null!;
    }

    // 4 progressive radial shockwave rings synchronized with NukeMath.EvaluateShockwaveRadius (up to 26.5m)!
    private static readonly (float TriggerRadius, float InnerR, float OuterR, float PressureKpa)[] ShockBands =
    [
        (7.5f,  5.0f,  9.8f,  1650f),
        (12.2f, 9.2f,  15.0f, 1080f),
        (17.5f, 14.2f, 20.5f,  650f),
        (23.0f, 19.5f, 26.5f,  360f)
    ];

    private GizmoCanvas _gizmo = null!;
    private Node3D _warheadsContainer = null!;
    private Node3D _cloudsContainer = null!;
    private readonly List<FallingWarhead> _falling = new(4);
    private readonly List<ActiveNuclearEvent> _activeEvents = new(4);

    private bool _isActive;
    private bool _airburstMode;
    private float _cooldown;
    private float _simClock;
    private float _pulseTime;

    private bool _scriptedAimActive;
    private Vector3 _scriptedAimTarget;

    public bool IsScriptedOverride => _scriptedAimActive;

    public override void _Ready()
    {
        Name = "NukeTool";

        _gizmo = new GizmoCanvas("NukeTargetGizmo");
        AddChild(_gizmo.Instance);

        _warheadsContainer = new Node3D { Name = "FallingNuclearWarheads" };
        AddChild(_warheadsContainer);

        _cloudsContainer = new Node3D { Name = "ActiveMushroomClouds" };
        AddChild(_cloudsContainer);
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

    public void ClearAllNukes()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
        for (int i = 0; i < _falling.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_falling[i].Root))
                _falling[i].Root.QueueFree();
        }
        _falling.Clear();

        for (int i = 0; i < _activeEvents.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_activeEvents[i].Cloud))
                _activeEvents[i].Cloud.QueueFree();
        }
        _activeEvents.Clear();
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
                _airburstMode = !_airburstMode;
                SandboxServices.Instance?.NotifyStatusToast(
                    _airburstMode ? "Nuke Mode: Airburst (+3.2m Wide Thermal Sweep)" : "Nuke Mode: Surface Burst (Crater + Dust Stem)");
                SandboxServices.Instance?.Audio?.PlayUiClick(_airburstMode ? 1.38f : 1.12f);
                GetViewport().SetInputAsHandled();
                return;
            }

            if (mb.ButtonIndex == MouseButton.Left && _cooldown <= 0f)
            {
                if (ToolRaycastUtil.TryAimWorldPoint(camera, mb.Position, PhysicsLayers.SolidWorld, out Vector3 aimPos, out _, out _))
                {
                    DropNukeAt(aimPos, _airburstMode);
                    _cooldown = LaunchCooldownSec;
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
            DrawTargetReticle(_scriptedAimTarget);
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

        DrawTargetReticle(aimPos);
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    public void TickActiveNukes(float dt)
    {
        float simDt = MathF.Min(dt, 1.0f / 24.0f);
        _pulseTime += simDt;
        if (_cooldown > 0f)
            _cooldown = MathF.Max(0f, _cooldown - simDt);

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        // 1. Advance falling nuclear warheads
        for (int i = _falling.Count - 1; i >= 0; i--)
        {
            FallingWarhead w = _falling[i];
            w.ElapsedSec += simDt;
            float u = Math.Clamp(w.ElapsedSec / w.FlightDurationSec, 0f, 1f);
            // Smooth terminal acceleration curve
            float ease = u * u * (0.35f + 0.65f * u);
            Vector3 pos = w.StartPos.Lerp(w.TargetPos, ease);
            w.Root.Position = pos;

            if (u >= 1.0f)
            {
                Vector3 gz = w.GroundZero;
                Vector3 burst = w.TargetPos;
                if (GodotObject.IsInstanceValid(w.Root))
                    w.Root.QueueFree();
                _falling.RemoveAt(i);
                DetonateNuke(gz, burst);
            }
        }

        // 2. Advance active nuclear mushroom clouds, progressive Mach shockwave bands & thermal decay-to-dust erosion!
        for (int i = _activeEvents.Count - 1; i >= 0; i--)
        {
            ActiveNuclearEvent ev = _activeEvents[i];
            ev.AgeSec += simDt;
            if (GodotObject.IsInstanceValid(ev.Cloud))
                ev.Cloud.StepCloud(simDt);

            // Step synchronized progressive shockwave rings as the visible Mach-stem shell crosses each radius!
            float currentShockR = NukeMath.EvaluateShockwaveRadius(ev.AgeSec);
            while (ev.NextBandIndex < ShockBands.Length && currentShockR >= ShockBands[ev.NextBandIndex].TriggerRadius)
            {
                var band = ShockBands[ev.NextBandIndex];
                ev.NextBandIndex++;

                if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
                {
                    voxel.ApplyNuclearShockwaveBand(
                        ev.BurstOrigin,
                        band.InnerR,
                        band.OuterR,
                        band.PressureKpa,
                        NukeMath.DecayDustRadiusMeters,
                        out _);

                    // Horizontal Mach-stem blast wind cleanly shears & blows the roofs/tops off nearby houses!
                    float roofInner = MathF.Max(5.2f, band.InnerR - 1.2f);
                    float roofOuter = MathF.Min(NukeMath.RoofBlowOffRadiusMeters, band.OuterR + 1.8f);
                    voxel.ApplyNuclearBlastWindRoofShear(ev.BurstOrigin, roofInner, roofOuter, out _);
                }

                PushPropsInBand(ev.BurstOrigin, band.InnerR, band.OuterR);

                SandboxServices.Instance?.FluidWater?.ApplyBlastImpulse(new BlastEvent(
                    ToNum(ev.BurstOrigin),
                    band.OuterR,
                    NukeMath.PeakShockwavePushSpeedMps,
                    0f,
                    0f));
                ToolController.Instance?.C4?.ApplyExternalForce(ev.BurstOrigin, band.OuterR, forceStrength: 420f);
            }

            // Progressive static thermal erosion: exposed ruined wall edges visibly decay & flake away into rising dust!
            if (ev.AgeSec >= 0.35f && ev.AgeSec <= NukeMath.ThermalErosionDurationSec)
            {
                ev.ErosionAccum += simDt;
                if (ev.ErosionAccum >= 0.14f)
                {
                    ev.ErosionAccum = 0f;
                    ev.ErosionStep++;
                    if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
                    {
                        voxel.ApplyNuclearThermalErosionTick(
                            ev.GroundZero,
                            maxRadiusMeters: NukeMath.DecayDustRadiusMeters,
                            maxVoxelsToErode: 34,
                            randomSeed: ev.ErosionStep * 7919 + (int)(ev.BornSimTime * 100f));
                    }
                }
            }

            if (ev.AgeSec >= NukeMath.CloudLifetimeSec)
            {
                if (GodotObject.IsInstanceValid(ev.Cloud))
                    ev.Cloud.QueueFree();
                _activeEvents.RemoveAt(i);
            }
        }
    }

    // =========================================================================
    // Public / Scripted Showcase API
    // =========================================================================

    public void SetScriptedAimPreview(Vector3 targetPos)
    {
        _scriptedAimActive = true;
        _scriptedAimTarget = targetPos;
        DrawTargetReticle(targetPos);
    }

    public void ClearScriptedAimPreview()
    {
        _scriptedAimActive = false;
        _gizmo.Clear();
    }

    public void DropNukeAt(Vector3 groundTarget, bool airburst = false, float customDescentSec = 0.88f)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        // Enforce concurrent cap cleanly
        while (_activeEvents.Count >= MaxConcurrentNukes)
        {
            if (GodotObject.IsInstanceValid(_activeEvents[0].Cloud))
                _activeEvents[0].Cloud.QueueFree();
            _activeEvents.RemoveAt(0);
        }

        Vector3 groundZero = new(groundTarget.X, MathF.Max(0.15f, groundTarget.Y), groundTarget.Z);
        Vector3 burstPos = airburst ? groundZero + Vector3.Up * NukeMath.AirburstAltitudeMeters : groundZero + Vector3.Up * 0.45f;
        Vector3 startPos = burstPos + new Vector3(-6.5f, NukeMath.DropStartAltitudeMeters, -4.5f);

        Node3D warheadRoot = BuildWarheadVisual(startPos, burstPos, out CpuParticles3D contrail);
        _warheadsContainer.AddChild(warheadRoot);

        _falling.Add(new FallingWarhead
        {
            Root = warheadRoot,
            StartPos = startPos,
            TargetPos = burstPos,
            GroundZero = groundZero,
            ElapsedSec = 0f,
            FlightDurationSec = MathF.Max(0.35f, customDescentSec),
            BornSimTime = _simClock,
            Contrail = contrail
        });

        SandboxServices.Instance?.Audio?.PlayUiClick(0.72f);
    }

    private void DetonateNuke(Vector3 groundZero, Vector3 burstOrigin)
    {
        var services = SandboxServices.Instance;
        if (services?.TimeRewind?.IsRewinding ?? false)
            return;

        // 1. Instant inner core thermal vaporization + crater + initial decay-to-dust overhangs!
        if (services?.Structural is IVoxelSandboxEngine voxel)
        {
            voxel.ApplyNuclearCoreDetonation(burstOrigin, NukeMath.VaporizeCoreRadiusMeters, out _);
        }

        // 2. Push immediate inner props outward
        PushPropsInBand(burstOrigin, 0f, NukeMath.VaporizeCoreRadiusMeters * 1.45f);

        // 3. Spawn towering 6-layer photorealistic boiling volumetric Mushroom Cloud!
        var cloud = new NukeMushroomCloudNode();
        _cloudsContainer.AddChild(cloud);
        cloud.Initialize(groundZero, _simClock);

        _activeEvents.Add(new ActiveNuclearEvent
        {
            GroundZero = groundZero,
            BurstOrigin = burstOrigin,
            BornSimTime = _simClock,
            AgeSec = 0f,
            NextBandIndex = 0,
            ErosionAccum = 0f,
            ErosionStep = 0,
            Cloud = cloud
        });

        // 4. Heavy deep seismic camera trauma & thunderous detonation boom!
        services?.Camera?.AddTrauma(0.95f);
        services?.Audio?.PlayBlast(burstOrigin, NukeMath.ShockwaveMaxRadiusMeters);
    }

    private void PushPropsInBand(Vector3 origin, float innerR, float outerR)
    {
        PhysicsDirectSpaceState3D? spaceState = GetWorld3D()?.DirectSpaceState;
        if (spaceState == null) return;

        var shape = new SphereShape3D { Radius = outerR };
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
                continue;

            float dist = rb.GlobalPosition.DistanceTo(origin);
            if (dist < innerR * 0.75f)
                continue;

            NumVec3 launch = NukeMath.ComputeNuclearPushVelocity(originNum, ToNum(rb.GlobalPosition));
            if (launch.LengthSquared() <= 0.04f)
                continue;

            rb.Sleeping = false;
            rb.ApplyCentralImpulse(ToGd(launch) * rb.Mass);

            Vector3 radial = rb.GlobalPosition - origin;
            Vector3 spinAxis = Vector3.Up.Cross(radial.LengthSquared() > 1e-4f ? radial.Normalized() : Vector3.Right);
            if (spinAxis.LengthSquared() > 1e-4f)
                rb.ApplyTorqueImpulse(spinAxis.Normalized() * (rb.Mass * 2.2f));
        }
    }

    private static Node3D BuildWarheadVisual(Vector3 startPos, Vector3 targetPos, out CpuParticles3D contrail)
    {
        var root = new Node3D { Name = "TacticalNukeWarhead", Position = startPos };
        Vector3 dir = (targetPos - startPos).Normalized();
        // Align -Y of bomb body along flight direction (nose pointing down along trajectory)
        Vector3 upAxis = -dir;
        Vector3 refRight = MathF.Abs(upAxis.Dot(Vector3.Right)) < 0.9f ? Vector3.Right : Vector3.Forward;
        Vector3 rightAxis = refRight.Cross(upAxis).Normalized();
        Vector3 fwdAxis = upAxis.Cross(rightAxis).Normalized();
        root.Basis = new Basis(rightAxis, upAxis, fwdAxis);

        var hullMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.22f, 0.25f, 0.23f),
            Metallic = 0.68f,
            Roughness = 0.32f
        };
        var hazardMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.96f, 0.76f, 0.12f),
            Metallic = 0.25f,
            Roughness = 0.35f,
            EmissionEnabled = true,
            Emission = new Color(0.96f, 0.68f, 0.10f),
            EmissionEnergyMultiplier = 1.4f
        };
        var noseGlowMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1.0f, 0.85f, 0.35f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.65f, 0.15f),
            EmissionEnergyMultiplier = 6.5f
        };

        // Main aerodynamic Mk-84/B61 fuselage
        root.AddChild(new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = 0.28f, BottomRadius = 0.24f, Height = 1.65f, RadialSegments = 14 },
            MaterialOverride = hullMat
        });
        // Pointed nose cone (pointing along -Y = velocity direction)
        root.AddChild(new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = 0.24f, BottomRadius = 0.03f, Height = 0.72f, RadialSegments = 14 },
            MaterialOverride = hullMat,
            Position = new Vector3(0f, -1.18f, 0f)
        });
        // Glowing nuclear nose beacon
        root.AddChild(new MeshInstance3D
        {
            Mesh = new SphereMesh { Radius = 0.10f, Height = 0.20f, RadialSegments = 10, Rings = 6 },
            MaterialOverride = noseGlowMat,
            Position = new Vector3(0f, -1.52f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });
        // High-visibility yellow nuclear hazard collar band
        root.AddChild(new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = 0.288f, BottomRadius = 0.288f, Height = 0.24f, RadialSegments = 14 },
            MaterialOverride = hazardMat,
            Position = new Vector3(0f, -0.35f, 0f)
        });
        // Cruciform stabilizing tail fins
        var finMesh = new BoxMesh { Size = new Vector3(1.15f, 0.55f, 0.055f) };
        root.AddChild(new MeshInstance3D
        {
            Mesh = finMesh,
            MaterialOverride = hullMat,
            Position = new Vector3(0f, 0.78f, 0f)
        });
        root.AddChild(new MeshInstance3D
        {
            Mesh = finMesh,
            MaterialOverride = hullMat,
            Position = new Vector3(0f, 0.78f, 0f),
            RotationDegrees = new Vector3(0f, 90f, 0f)
        });

        // Subtle sunlit white vapor contrail streaking behind the falling bomb
        var trailMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var grad = new Gradient();
        grad.SetOffset(0, 0.0f);
        grad.SetColor(0, new Color(1.0f, 0.94f, 0.84f, 0.72f));
        grad.SetOffset(1, 1.0f);
        grad.SetColor(1, new Color(0.92f, 0.92f, 0.92f, 0.0f));

        contrail = new CpuParticles3D
        {
            Amount = 48,
            Lifetime = 0.55f,
            Emitting = true,
            LocalCoords = false,
            Mesh = new SphereMesh { Radius = 0.16f, Height = 0.32f, RadialSegments = 8, Rings = 5, Material = trailMat },
            Direction = Vector3.Up,
            Spread = 12f,
            Gravity = Vector3.Zero,
            InitialVelocityMin = 0.5f,
            InitialVelocityMax = 1.6f,
            ColorRamp = grad,
            Position = new Vector3(0f, 1.05f, 0f)
        };
        root.AddChild(contrail);

        return root;
    }

    private void DrawTargetReticle(Vector3 target)
    {
        _gizmo.Clear();

        float pulse = 0.90f + 0.10f * MathF.Sin(_pulseTime * 7.5f);
        Color coreCol = new(1.00f, 0.76f, 0.14f, 0.95f);  // Nuclear warning yellow-gold
        Color decayCol = new(1.00f, 0.42f, 0.10f, 0.52f); // Thermal decay-to-dust zone ring
        Color shockCol = new(1.00f, 0.88f, 0.55f, 0.25f); // Outer shockwave sweep ring

        _gizmo.AddRing(target, Vector3.Up, 0.75f * pulse, 20, coreCol, 0.06f);
        _gizmo.AddRing(target, Vector3.Up, NukeMath.VaporizeCoreRadiusMeters, 36, coreCol, 0.05f);
        _gizmo.AddRing(target, Vector3.Up, NukeMath.DecayDustRadiusMeters, 48, decayCol, 0.04f);
        _gizmo.AddRing(target, Vector3.Up, NukeMath.ShockwaveMaxRadiusMeters, 56, shockCol, 0.03f);

        // Tactical crosshair ticks & vertical drop beacon line
        float cross = 2.6f * pulse;
        _gizmo.AddLine(target + new Vector3(-cross, 0.08f, 0f), target + new Vector3(cross, 0.08f, 0f), coreCol);
        _gizmo.AddLine(target + new Vector3(0f, 0.08f, -cross), target + new Vector3(0f, 0.08f, cross), coreCol);
        _gizmo.AddLine(target + new Vector3(0f, 0.08f, 0f), target + new Vector3(0f, 12.0f, 0f), new Color(1.0f, 0.82f, 0.25f, 0.45f));

        _gizmo.Commit();
    }

    private void SyncRewindCleanup(float cursorSimTime)
    {
        for (int i = _falling.Count - 1; i >= 0; i--)
        {
            if (cursorSimTime < _falling[i].BornSimTime - 0.02f)
            {
                if (GodotObject.IsInstanceValid(_falling[i].Root))
                    _falling[i].Root.QueueFree();
                _falling.RemoveAt(i);
            }
        }
        for (int i = _activeEvents.Count - 1; i >= 0; i--)
        {
            if (cursorSimTime < _activeEvents[i].BornSimTime - 0.02f)
            {
                if (GodotObject.IsInstanceValid(_activeEvents[i].Cloud))
                    _activeEvents[i].Cloud.QueueFree();
                _activeEvents.RemoveAt(i);
            }
        }
    }

    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
}
