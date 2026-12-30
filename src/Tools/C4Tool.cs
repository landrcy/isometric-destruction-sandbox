using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 8: Remote C4 Demolition Charges (hotkey 8).
/// - 2x stronger than Throwable Dynamite (TNT): 700 structural damage (~1,015 kPa peak blast pressure),
///   620 blast impulse, 3.40m blast radius — punches clean through Reinforced Concrete + Rebar and
///   even breaches Structural Steel at point-blank range!
/// - Left-click sticks a physical C4 charge flush onto ANY surface (static walls, roofs, glass, floors,
///   dynamic voxel islands, barrels, or anvils) up to 15 active charges simultaneously.
/// - Right-click (or global G / HUD button) detonates all placed C4 charges.
/// - Physically tracks moving/falling attached bodies, re-attaches when static walls break into falling
///   chunks, detonates on physical impact force / host slam / God Hand punch / sympathetic explosions,
///   and supports lossless 15-second Time Rewind.
/// </summary>
public partial class C4Tool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.RemoteC4;
    public const int MaxPlacedCharges = C4DemolitionMath.MaxPlacedCharges;

    private readonly List<PlantedC4Charge> _charges = new(24);
    private Node3D _chargesContainer = null!;
    private Node3D _ghostPreview = null!;
    private StandardMaterial3D _ghostMat = null!;
    private bool _isActive;
    private float _simClock;
    private float _placeCooldown;
    private float _pulseTime;
    private int _lastNotifiedArmedCount = -1;

    public int ArmedCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _charges.Count; i++)
            {
                PlantedC4Charge c = _charges[i];
                if (GodotObject.IsInstanceValid(c) && !c.IsQueuedForDeletion() && c.IsActiveInWorld)
                    count++;
            }
            return count;
        }
    }

    public event Action<int>? ArmedCountChanged;

    public override void _Ready()
    {
        Name = "C4Tool";
        _chargesContainer = new Node3D { Name = "PlantedC4Charges" };
        AddChild(_chargesContainer);

        _ghostPreview = BuildGhostSatchel(out _ghostMat);
        _ghostPreview.Visible = false;
        AddChild(_ghostPreview);

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.BlastTriggered += OnBlastTriggered;
            SandboxServices.Instance.AntimatterTriggered += OnAntimatterTriggered;
            SandboxServices.Instance.AntimatterPullTicked += OnAntimatterPullTicked;
        }
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.BlastTriggered -= OnBlastTriggered;
            SandboxServices.Instance.AntimatterTriggered -= OnAntimatterTriggered;
            SandboxServices.Instance.AntimatterPullTicked -= OnAntimatterPullTicked;
        }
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

        if (_placeCooldown > 0f)
            _placeCooldown = MathF.Max(0f, _placeCooldown - dt);

        TickChargesPhysics(dt, rewind?.IsRewinding ?? false);
    }

    private static Node3D BuildGhostSatchel(out StandardMaterial3D ghostMat)
    {
        var root = new Node3D { Name = "C4GhostPreview" };
        ghostMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.22f, 0.92f, 0.62f, 0.52f),
            EmissionEnabled = true,
            Emission = new Color(0.18f, 0.90f, 0.58f),
            EmissionEnergyMultiplier = 1.35f
        };

        var pack = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.42f, 0.13f, 0.28f) },
            Position = new Vector3(0f, 0.065f, 0f),
            MaterialOverride = ghostMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        root.AddChild(pack);

        var cap = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.13f, 0.055f, 0.11f) },
            Position = new Vector3(0.08f, 0.155f, 0f),
            MaterialOverride = ghostMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        root.AddChild(cap);
        return root;
    }

    public void OnActivated()
    {
        _isActive = true;
    }

    public void OnDeactivated()
    {
        _isActive = false;
        _ghostPreview.Visible = false;
    }

    /// <summary>Hides hover ghost preview cleanly (e.g. when HUD is hidden) without wiping planted charges.</summary>
    public void ClearActiveState()
    {
        _ghostPreview.Visible = false;
    }

    /// <summary>Removes all active and retired C4 charges on full arena reset / Clear All.</summary>
    public void ClearAllCharges()
    {
        _ghostPreview.Visible = false;
        for (int i = 0; i < _charges.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_charges[i]))
                _charges[i].QueueFree();
        }
        _charges.Clear();
        NotifyCountChanged(force: true);
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
                return;

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (_placeCooldown > 0f) return;
                if (TryPlaceC4AtCursor(camera, mb.Position) != null)
                {
                    _placeCooldown = 0.09f;
                    GetViewport().SetInputAsHandled();
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                if (DetonateAll() > 0)
                {
                    GetViewport().SetInputAsHandled();
                }
            }
        }
    }

    public void Tick(float dt, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi)
        {
            _ghostPreview.Visible = false;
            return;
        }

        _pulseTime += dt;
        Vector2 mousePos = GetViewport().GetMousePosition();
        if (ToolRaycastUtil.TryRaycast(camera, mousePos, PhysicsLayers.C4Attachable, out RaycastHit hit))
        {
            bool atCap = !C4DemolitionMath.CanPlaceAnotherCharge(ArmedCount);
            float pulse = 0.85f + 0.35f * MathF.Sin(_pulseTime * (atCap ? 10f : 4f));
            Color col = atCap
                ? new Color(0.98f, 0.24f, 0.18f, 0.56f)
                : new Color(0.24f, 0.92f, 0.62f, 0.50f);
            _ghostMat.AlbedoColor = col;
            _ghostMat.Emission = new Color(col.R, col.G, col.B);
            _ghostMat.EmissionEnergyMultiplier = (atCap ? 1.85f : 1.25f) * pulse;

            _ghostPreview.Visible = true;
            _ghostPreview.GlobalTransform = new Transform3D(
                ToolRaycastUtil.BuildBasisFromUpNormal(hit.Normal),
                hit.Position + hit.Normal.Normalized() * 0.014f
            );
        }
        else
        {
            _ghostPreview.Visible = false;
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Called every render frame by ToolController regardless of active tool/mode so blinking LEDs
    /// remain responsive and smooth.
    /// </summary>
    public void TickPlantedCharges(float dt)
    {
        if (_charges.Count == 0) return;

        for (int i = _charges.Count - 1; i >= 0; i--)
        {
            PlantedC4Charge c = _charges[i];
            if (c == null || !GodotObject.IsInstanceValid(c) || c.IsQueuedForDeletion())
            {
                _charges.RemoveAt(i);
                continue;
            }
            c.TickVisuals(dt);
        }

        NotifyCountChanged();
    }

    private void TickChargesPhysics(float dt, bool isRewinding)
    {
        if (_charges.Count == 0) return;

        for (int i = _charges.Count - 1; i >= 0; i--)
        {
            PlantedC4Charge c = _charges[i];
            if (c == null || !GodotObject.IsInstanceValid(c) || c.IsQueuedForDeletion())
            {
                _charges.RemoveAt(i);
                continue;
            }

            if (isRewinding)
            {
                c.SyncRewindState(_simClock);
                continue;
            }

            c.TickPhysicsCharge(dt, _simClock);

            if (c.ShouldExpireFromRewindBuffer(_simClock))
            {
                c.QueueFree();
                _charges.RemoveAt(i);
            }
        }

        NotifyCountChanged();
    }

    public PlantedC4Charge? TryPlaceC4AtCursor(Camera3D camera, Vector2 screenPos)
    {
        if (!ToolRaycastUtil.TryRaycast(camera, screenPos, PhysicsLayers.C4Attachable, out RaycastHit hit))
            return null;

        return TryPlaceC4AtWorld(hit.Position, hit.Normal, hit.Collider as Node3D);
    }

    /// <summary>
    /// Sticks a live Remote C4 charge flush onto the specified world surface &amp; optional host body
    /// (enforcing the hard 15-charge simultaneous limit).
    /// </summary>
    public PlantedC4Charge? TryPlaceC4AtWorld(Vector3 surfaceWorldPos, Vector3 surfaceNormal, Node3D? hostNode = null)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return null;

        int liveCount = ArmedCount;
        if (!C4DemolitionMath.CanPlaceAnotherCharge(liveCount))
        {
            SandboxServices.Instance?.Audio?.PlayUiClick(0.62f);
            SandboxServices.Instance?.NotifyStatusToast($"C4 limit reached ({MaxPlacedCharges}/{MaxPlacedCharges}) — Right-click to detonate");
            return null;
        }

        Vector3 n = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        Transform3D worldXf = new Transform3D(
            ToolRaycastUtil.BuildBasisFromUpNormal(n),
            surfaceWorldPos + n * 0.012f
        );

        var charge = new PlantedC4Charge();
        _chargesContainer.AddChild(charge);
        charge.Attach(worldXf, surfaceWorldPos, n, hostNode, _chargesContainer, _simClock);
        _charges.Add(charge);

        SandboxServices.Instance?.Audio?.PlayC4Beep(surfaceWorldPos);
        NotifyCountChanged(force: true);
        return charge;
    }

    /// <summary>
    /// Detonates ALL currently armed C4 charges (called on Right-Click when C4 is selected,
    /// global G key, or HUD Detonate button). Returns the number of charges triggered.
    /// </summary>
    public int DetonateAll()
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return 0;

        C4Config cfg = SandboxServices.Instance?.Catalog?.Tools?.C4 ?? new C4Config();

        // Collect all armed targets first so simultaneous detonation on charge[0] (which emits
        // BlastTriggered -> OnBlastTriggered) never hijacks remaining charges into delayed sympathetic mode!
        var targets = new List<PlantedC4Charge>(_charges.Count);
        for (int i = 0; i < _charges.Count; i++)
        {
            PlantedC4Charge charge = _charges[i];
            if (GodotObject.IsInstanceValid(charge) && charge.IsActiveInWorld && !charge.IsCountdownActive)
                targets.Add(charge);
        }

        int triggeredCount = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            PlantedC4Charge charge = targets[i];
            if (!GodotObject.IsInstanceValid(charge) || !charge.IsActiveInWorld)
                continue;

            if (cfg.SequentialDetonation)
            {
                float delay = triggeredCount * MathF.Max(0.02f, cfg.SequentialDelaySec);
                charge.ArmDetonation(delay, cfg);
            }
            else
            {
                charge.DetonateImmediately(cfg);
            }
            triggeredCount++;
        }

        if (triggeredCount > 0)
        {
            SandboxServices.Instance?.Audio?.PlayUiClick(1.38f);
            NotifyCountChanged(force: true);
        }

        return triggeredCount;
    }

    /// <summary>
    /// Applies a non-explosive physical force wave (such as a God Hand Telekinetic Shockwave Punch)
    /// and detonates any planted C4 charge receiving sufficient shock force.
    /// </summary>
    public int ApplyExternalForce(Vector3 forceOrigin, float radiusMeters, float forceStrength)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return 0;

        int triggered = 0;
        C4Config cfg = SandboxServices.Instance?.Catalog?.Tools?.C4 ?? new C4Config();
        NumVec3 numOrigin = PropPhysicsUtil.ToSys(forceOrigin);

        PlantedC4Charge[] snapshot = _charges.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            PlantedC4Charge c = snapshot[i];
            if (!GodotObject.IsInstanceValid(c) || !c.IsActiveInWorld || c.IsCountdownActive)
                continue;

            if (C4DemolitionMath.ShouldDetonateFromForceEvent(
                numOrigin,
                radiusMeters,
                forceStrength,
                PropPhysicsUtil.ToSys(c.GlobalPosition)))
            {
                c.ArmDetonation(0.0f, cfg);
                triggered++;
            }
        }

        if (triggered > 0)
            NotifyCountChanged(force: true);

        return triggered;
    }

    private void OnBlastTriggered(BlastEvent blast)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        C4Config cfg = SandboxServices.Instance?.Catalog?.Tools?.C4 ?? new C4Config();
        PlantedC4Charge[] snapshot = _charges.ToArray();
        bool anyTriggered = false;

        for (int i = 0; i < snapshot.Length; i++)
        {
            PlantedC4Charge c = snapshot[i];
            if (!GodotObject.IsInstanceValid(c) || !c.IsActiveInWorld)
                continue;

            if (C4DemolitionMath.TryComputeSympatheticBlastDelay(
                blast.WorldOrigin,
                blast.Radius,
                PropPhysicsUtil.ToSys(c.GlobalPosition),
                out float delaySec))
            {
                c.TriggerSympatheticDetonation(delaySec, cfg);
                anyTriggered = true;
            }
        }

        if (anyTriggered)
            NotifyCountChanged();
    }

    private void OnAntimatterTriggered(Vector3 origin, float radius)
    {
        PlantedC4Charge[] snapshot = _charges.ToArray();
        bool anyErased = false;
        for (int i = 0; i < snapshot.Length; i++)
        {
            PlantedC4Charge c = snapshot[i];
            if (!GodotObject.IsInstanceValid(c) || !c.IsActiveInWorld)
                continue;

            if (c.GlobalPosition.DistanceTo(origin) <= radius + 0.25f)
            {
                c.AnnihilateSilently(_simClock);
                anyErased = true;
            }
        }

        if (anyErased)
            NotifyCountChanged(force: true);
    }

    private void OnAntimatterPullTicked(Vector3 origin, float eatRadius, float pullRadius, float pullStrength, float dt)
    {
        PlantedC4Charge[] snapshot = _charges.ToArray();
        bool anyErased = false;
        for (int i = 0; i < snapshot.Length; i++)
        {
            PlantedC4Charge c = snapshot[i];
            if (!GodotObject.IsInstanceValid(c) || !c.IsActiveInWorld)
                continue;

            if (c.GlobalPosition.DistanceTo(origin) <= eatRadius + 0.20f)
            {
                c.AnnihilateSilently(_simClock);
                anyErased = true;
            }
        }

        if (anyErased)
            NotifyCountChanged(force: true);
    }

    private void NotifyCountChanged(bool force = false)
    {
        int armed = ArmedCount;
        if (force || armed != _lastNotifiedArmedCount)
        {
            _lastNotifiedArmedCount = armed;
            ArmedCountChanged?.Invoke(armed);
        }
    }
}

/// <summary>
/// A single planted C4 charge stuck flush onto any static voxel wall or dynamic RigidBody3D.
/// Features a procedural military demolition pack with blinking red LED, a real Jolt Area3D
/// kinetic force sensor, attached-body shock detection, static-to-dynamic chunk re-attachment,
/// sympathetic blast detonation, and lossless 15-second Time Rewind retirement/restoration.
/// </summary>
public partial class PlantedC4Charge : Node3D
{
    private const float RewindRetentionSec = 16.5f;

    private Node3D? _hostNode;
    private RigidBody3D? _hostRigidBody;
    private Transform3D _localAttachTransform;
    private Transform3D _initialWorldTransform;
    private Node? _vfxParent;

    private bool _anchoredToStaticVoxel;
    private Vector3 _anchorVoxelSamplePos;
    private bool _isFallingFree;
    private Vector3 _freeVelocity;
    private Vector3 _prevWorldPos;
    private Vector3 _prevHostLinearVel;
    private bool _hasPrevHostVel;
    private float _spawnGraceSec = 0.14f;

    private Area3D _impactSensor = null!;
    private StandardMaterial3D _ledMat = null!;
    private OmniLight3D _ledLight = null!;
    private float _blinkElapsed;
    private bool _beepedPreBlast;

    private C4Config? _detonateCfg;
    private float _countdownRemaining;
    private float _simClock;
    private bool _pendingForceDetonation;

    public float BornSimTime { get; private set; }
    public float RetiredAtSimTime { get; private set; } = -1f;
    public bool HiddenForRewind { get; private set; }
    public bool IsCountdownActive { get; private set; }
    public bool IsDetonated { get; private set; }
    public bool IsActiveInWorld => !IsDetonated && !HiddenForRewind && Visible;

    public void Attach(
        Transform3D worldTransform,
        Vector3 surfaceHitPos,
        Vector3 surfaceNormal,
        Node3D? hostNode,
        Node vfxParent,
        float simTime)
    {
        BornSimTime = simTime;
        _simClock = simTime;
        _initialWorldTransform = worldTransform;
        GlobalTransform = worldTransform;
        _prevWorldPos = worldTransform.Origin;
        _vfxParent = vfxParent;

        BindHost(hostNode, worldTransform);

        // If attached to a static voxel structure (not a dynamic RigidBody3D and not the baseplate),
        // remember the exact solid voxel directly behind the charge so we know immediately if it breaks!
        _anchoredToStaticVoxel = false;
        if (_hostRigidBody == null && SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel)
        {
            Vector3 probe = surfaceHitPos - surfaceNormal * 0.055f;
            if (probe.Y > 0.02f && voxel.IsStaticVoxelSolidAt(probe))
            {
                _anchoredToStaticVoxel = true;
                _anchorVoxelSamplePos = probe;
            }
        }

        BuildVisuals();
        BuildImpactSensor();
    }

    private void BindHost(Node3D? hostNode, Transform3D currentWorldTransform)
    {
        _hostNode = hostNode;
        _hostRigidBody = hostNode as RigidBody3D;
        _hasPrevHostVel = false;

        if (_hostNode != null && GodotObject.IsInstanceValid(_hostNode) && _hostNode.IsInsideTree())
        {
            _localAttachTransform = _hostNode.GlobalTransform.AffineInverse() * currentWorldTransform;
            if (_hostRigidBody != null)
            {
                _prevHostLinearVel = _hostRigidBody.LinearVelocity;
                _hasPrevHostVel = true;
            }
        }
    }

    private void BuildVisuals()
    {
        // Military olive-drab C4 composition brick + dark anodized backplate + black cinch straps + timer module
        var packMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.28f, 0.31f, 0.24f),
            Roughness = 0.68f,
            Metallic = 0.08f
        };

        var plateMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.14f, 0.16f, 0.19f),
            Roughness = 0.44f,
            Metallic = 0.62f
        };

        var strapMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.10f, 0.11f, 0.13f),
            Roughness = 0.56f,
            Metallic = 0.25f
        };

        var wireMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.86f, 0.48f, 0.18f),
            Roughness = 0.38f,
            Metallic = 0.72f
        };

        // Dark adhesive/magnetic mounting backplate flush against target surface
        AddChild(new MeshInstance3D
        {
            Name = "MountPlate",
            Mesh = new BoxMesh { Size = new Vector3(0.44f, 0.024f, 0.30f) },
            Position = new Vector3(0f, 0.012f, 0f),
            MaterialOverride = plateMat
        });

        // Two twin molded C4 demolition blocks side-by-side
        var blockMesh = new BoxMesh { Size = new Vector3(0.195f, 0.108f, 0.265f) };
        foreach (float bx in new[] { -0.104f, 0.104f })
        {
            AddChild(new MeshInstance3D
            {
                Mesh = blockMesh,
                Position = new Vector3(bx, 0.074f, 0f),
                MaterialOverride = packMat
            });
        }

        // Twin matte-black cinch straps clamping the blocks to the backplate
        var strapMesh = new BoxMesh { Size = new Vector3(0.055f, 0.126f, 0.290f) };
        foreach (float sx in new[] { -0.125f, 0.125f })
        {
            AddChild(new MeshInstance3D
            {
                Mesh = strapMesh,
                Position = new Vector3(sx, 0.074f, 0f),
                MaterialOverride = strapMat
            });
        }

        // Tactical electronics detonator receiver module mounted atop center
        AddChild(new MeshInstance3D
        {
            Name = "DetonatorModule",
            Mesh = new BoxMesh { Size = new Vector3(0.14f, 0.052f, 0.13f) },
            Position = new Vector3(0f, 0.148f, 0f),
            MaterialOverride = plateMat
        });

        // Blasting-cap copper wire leading from timer into left C4 block
        AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.085f, 0.018f, 0.018f) },
            Position = new Vector3(-0.085f, 0.136f, 0.025f),
            MaterialOverride = wireMat
        });

        // High-visibility blinking crimson detonator LED dome
        _ledMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1.0f, 0.16f, 0.12f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.14f, 0.10f),
            EmissionEnergyMultiplier = 4.2f
        };

        AddChild(new MeshInstance3D
        {
            Name = "BeaconLed",
            Mesh = new SphereMesh { Radius = 0.044f, Height = 0.088f, RadialSegments = 10, Rings = 6 },
            Position = new Vector3(0.03f, 0.184f, 0f),
            MaterialOverride = _ledMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });

        _ledLight = new OmniLight3D
        {
            Name = "BeaconLight",
            Position = new Vector3(0.03f, 0.24f, 0f),
            LightColor = new Color(1.0f, 0.16f, 0.12f),
            LightEnergy = 1.6f,
            OmniRange = 2.4f,
            ShadowEnabled = false
        };
        AddChild(_ledLight);
    }

    private void BuildImpactSensor()
    {
        // Real Jolt Area3D force sensor so falling anvils, flying rubble, rolling barrels,
        // or God Hand flung debris striking the planted C4 trigger immediate force detonation!
        _impactSensor = new Area3D
        {
            Name = "C4ForceSensor",
            CollisionLayer = PhysicsLayers.InteractiveProp,
            CollisionMask = PhysicsLayers.CompoundIsland
                | PhysicsLayers.VoronoiShard
                | PhysicsLayers.InteractiveProp
                | PhysicsLayers.ToolProjectile,
            Monitoring = true,
            Monitorable = false
        };

        _impactSensor.AddChild(new CollisionShape3D
        {
            Name = "C4SensorBox",
            Shape = new BoxShape3D { Size = new Vector3(0.50f, 0.26f, 0.36f) },
            Position = new Vector3(0f, 0.11f, 0f)
        });

        _impactSensor.BodyEntered += OnForceSensorBodyEntered;
        AddChild(_impactSensor);
    }

    private void OnForceSensorBodyEntered(Node3D body)
    {
        if (!IsActiveInWorld || _spawnGraceSec > 0f)
            return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;
        if (ReferenceEquals(body, _hostNode) || ReferenceEquals(body, _hostRigidBody))
            return;

        if (body is RigidBody3D rb)
        {
            Vector3 chargeVel = _hostRigidBody != null && GodotObject.IsInstanceValid(_hostRigidBody)
                ? _hostRigidBody.LinearVelocity
                : (_isFallingFree ? _freeVelocity : Vector3.Zero);
            float relSpeed = (rb.LinearVelocity - chargeVel).Length();

            if (C4DemolitionMath.ShouldDetonateFromImpact(rb.Mass, relSpeed))
            {
                _pendingForceDetonation = true;
            }
        }
    }

    public void ArmDetonation(float delaySec, C4Config cfg)
    {
        if (!IsActiveInWorld || IsCountdownActive) return;
        IsCountdownActive = true;
        _countdownRemaining = MathF.Max(0f, delaySec);
        _detonateCfg = cfg;
        _beepedPreBlast = false;

        if (_countdownRemaining <= 0.0001f)
            DetonateNow();
    }

    public void TriggerSympatheticDetonation(float delaySec, C4Config cfg)
    {
        if (!IsActiveInWorld) return;
        _detonateCfg ??= cfg;
        if (!IsCountdownActive)
        {
            IsCountdownActive = true;
            _countdownRemaining = MathF.Max(0.02f, delaySec);
            _beepedPreBlast = false;
        }
        else
        {
            _countdownRemaining = MathF.Min(_countdownRemaining, MathF.Max(0.02f, delaySec));
        }
    }

    public void DetonateImmediately(C4Config? cfgOverride = null)
    {
        if (!IsActiveInWorld) return;
        _detonateCfg = cfgOverride ?? _detonateCfg ?? SandboxServices.Instance?.Catalog?.Tools?.C4 ?? new C4Config();
        DetonateNow();
    }

    public void AnnihilateSilently(float simTime)
    {
        if (!IsActiveInWorld) return;
        _simClock = simTime;
        RetireCharge(simTime);
    }

    public bool ShouldExpireFromRewindBuffer(float currentSimTime) =>
        IsDetonated && RetiredAtSimTime >= 0f && (currentSimTime - RetiredAtSimTime) > RewindRetentionSec;

    public void TickVisuals(float dt)
    {
        if (!IsActiveInWorld) return;

        _blinkElapsed += dt;

        // Crisp tactical beacon blink (2.2 Hz idle red, 16 Hz urgent amber-white strobe when detonating)
        float freq = IsCountdownActive ? 16.0f : 2.2f;
        bool on = MathF.Sin(_blinkElapsed * freq * MathF.Tau) > 0.0f;

        Color col = IsCountdownActive
            ? (on ? new Color(1.0f, 0.94f, 0.36f) : new Color(1.0f, 0.12f, 0.08f))
            : (on ? new Color(1.0f, 0.16f, 0.12f) : new Color(0.28f, 0.05f, 0.04f));

        _ledMat.AlbedoColor = col;
        _ledMat.Emission = col;
        _ledMat.EmissionEnergyMultiplier = on ? (IsCountdownActive ? 7.5f : 4.2f) : 0.35f;
        _ledLight.LightColor = col;
        _ledLight.LightEnergy = on ? (IsCountdownActive ? 3.4f : 1.5f) : 0.05f;
    }

    public void TickPhysicsCharge(float dt, float simTime)
    {
        _simClock = simTime;
        if (!IsActiveInWorld) return;

        if (_pendingForceDetonation)
        {
            _pendingForceDetonation = false;
            DetonateImmediately();
            return;
        }

        if (_spawnGraceSec > 0f)
            _spawnGraceSec = MathF.Max(0f, _spawnGraceSec - dt);

        // 1. Track attached dynamic RigidBody3D (barrel, anvil, dynamic voxel island) & detect hard shock jolts!
        if (_hostRigidBody != null)
        {
            if (GodotObject.IsInstanceValid(_hostRigidBody) && _hostRigidBody.IsInsideTree() && _hostRigidBody.Visible)
            {
                GlobalTransform = _hostRigidBody.GlobalTransform * _localAttachTransform;

                Vector3 curVel = _hostRigidBody.LinearVelocity;
                if (_hasPrevHostVel && _spawnGraceSec <= 0f)
                {
                    float deltaSpeed = (curVel - _prevHostLinearVel).Length();
                    if (C4DemolitionMath.ShouldDetonateFromImpact(0f, 0f, deltaSpeed))
                    {
                        DetonateImmediately();
                        return;
                    }
                }
                _prevHostLinearVel = curVel;
                _hasPrevHostVel = true;
            }
            else
            {
                // Attached dynamic prop/island was shattered or destroyed under force -> detonate!
                _hostRigidBody = null;
                _hostNode = null;
                if (_spawnGraceSec <= 0f)
                {
                    DetonateImmediately();
                    return;
                }
                _isFallingFree = true;
                _freeVelocity = Vector3.Zero;
            }
        }
        // 2. Track non-RigidBody Node3D host (e.g. static mesh/chunk) + check static voxel support!
        else if (_anchoredToStaticVoxel)
        {
            if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel
                && !voxel.IsStaticVoxelSolidAt(_anchorVoxelSamplePos))
            {
                _anchoredToStaticVoxel = false;

                // Did the static wall behind us break into a dynamic VoxelIslandBody?
                RigidBody3D? detachedIsland = voxel.FindNearestDynamicIsland(GlobalPosition, 0.85f);
                if (detachedIsland != null)
                {
                    float breakSpeed = detachedIsland.LinearVelocity.Length();
                    if (breakSpeed >= C4DemolitionMath.DetachedWallShockSpeedMps && _spawnGraceSec <= 0f)
                    {
                        // Violent smash/blast broke the wall right behind the C4 -> force-detonate!
                        DetonateImmediately();
                        return;
                    }

                    // Wall broke gently (e.g. undermined collapse) -> ride the falling chunk down until slam!
                    BindHost(detachedIsland, GlobalTransform);
                }
                else
                {
                    // Anchor voxel burned out or shattered away -> fall freely under gravity
                    _hostNode = null;
                    _isFallingFree = true;
                    _freeVelocity = Vector3.Zero;
                }
            }
        }
        else if (_hostNode != null)
        {
            if (GodotObject.IsInstanceValid(_hostNode) && _hostNode.IsInsideTree())
            {
                GlobalTransform = _hostNode.GlobalTransform * _localAttachTransform;
            }
            else
            {
                _hostNode = null;
                _isFallingFree = true;
                _freeVelocity = Vector3.Zero;
            }
        }
        // 3. Free-falling detached C4 (e.g. wood wall burned away behind it)
        else if (_isFallingFree)
        {
            _freeVelocity.Y -= 9.8f * dt;
            Vector3 nextPos = GlobalPosition + _freeVelocity * dt;
            if (nextPos.Y <= 0.02f)
            {
                float impactSpeed = MathF.Abs(_freeVelocity.Y);
                nextPos.Y = 0.02f;
                GlobalPosition = nextPos;
                _isFallingFree = false;
                _freeVelocity = Vector3.Zero;

                if (impactSpeed >= 5.5f && _spawnGraceSec <= 0f)
                {
                    DetonateImmediately();
                    return;
                }
            }
            else
            {
                GlobalPosition = nextPos;
            }
        }

        // 4. Continuously check overlapping heavy/fast bodies in sensor (catches bodies that accelerate while touching!)
        if (_spawnGraceSec <= 0f && _impactSensor.Monitoring)
        {
            var bodies = _impactSensor.GetOverlappingBodies();
            if (bodies.Count > 0)
            {
                Vector3 chargeVel = _hostRigidBody != null && GodotObject.IsInstanceValid(_hostRigidBody)
                    ? _hostRigidBody.LinearVelocity
                    : (_isFallingFree ? _freeVelocity : (GlobalPosition - _prevWorldPos) / MathF.Max(0.001f, dt));

                for (int i = 0; i < bodies.Count; i++)
                {
                    if (bodies[i] is not RigidBody3D rb) continue;
                    if (ReferenceEquals(rb, _hostNode) || ReferenceEquals(rb, _hostRigidBody)) continue;

                    float relSpeed = (rb.LinearVelocity - chargeVel).Length();
                    if (C4DemolitionMath.ShouldDetonateFromImpact(rb.Mass, relSpeed))
                    {
                        DetonateImmediately();
                        return;
                    }
                }
            }
        }

        _prevWorldPos = GlobalPosition;

        // 5. Armed detonation countdown (immediate or staggered/sympathetic)
        if (!IsCountdownActive)
            return;

        _countdownRemaining -= dt;
        if (!_beepedPreBlast && _countdownRemaining <= 0.10f && _countdownRemaining > 0.008f)
        {
            _beepedPreBlast = true;
            SandboxServices.Instance?.Audio?.PlayC4Beep(GlobalPosition);
        }

        if (_countdownRemaining <= 0f)
        {
            DetonateNow();
        }
    }

    private void DetonateNow()
    {
        if (IsDetonated) return;

        C4Config cfg = _detonateCfg ?? SandboxServices.Instance?.Catalog?.Tools?.C4 ?? new C4Config();
        Vector3 pos = GlobalPosition;
        Node3D? attachedHost = _hostNode;

        RetireCharge(_simClock);

        if (attachedHost != null && GodotObject.IsInstanceValid(attachedHost) && PropPhysicsUtil.IsVoronoiShardCollider(attachedHost))
        {
            SandboxServices.Instance?.Structural?.ApplyDamageToShardBody(
                attachedHost,
                pos,
                cfg.StructuralDamage * 1.4f,
                Math.Clamp(cfg.BlastImpulse * 0.55f, 80f, 380f)
            );
        }

        // High-energy white-gold C4 flash (noticeably punchier than Dynamite!)
        if (_vfxParent != null && GodotObject.IsInstanceValid(_vfxParent))
            PropPhysicsUtil.SpawnBlastFlashVfx(_vfxParent, pos, cfg.BlastRadius * 1.12f, new Color(1.0f, 0.84f, 0.36f));

        SandboxServices.Instance?.TriggerBlast(new BlastEvent(
            PropPhysicsUtil.ToSys(pos),
            cfg.BlastRadius,
            cfg.BlastImpulse,
            cfg.StructuralDamage,
            cfg.FireSplashRadius
        ));
    }

    private void RetireCharge(float simTime)
    {
        IsDetonated = true;
        IsCountdownActive = false;
        _pendingForceDetonation = false;
        RetiredAtSimTime = simTime;
        Visible = false;
        _ledLight.Visible = false;
        if (GodotObject.IsInstanceValid(_impactSensor))
            _impactSensor.SetDeferred(Area3D.PropertyName.Monitoring, false);
    }

    public void SyncRewindState(float cursorSimTime)
    {
        _simClock = cursorSimTime;

        if (cursorSimTime < BornSimTime - 0.005f)
        {
            HiddenForRewind = true;
            _pendingForceDetonation = false;
            Visible = false;
            _ledLight.Visible = false;
            if (GodotObject.IsInstanceValid(_impactSensor))
                _impactSensor.SetDeferred(Area3D.PropertyName.Monitoring, false);
            return;
        }

        HiddenForRewind = false;

        if (IsDetonated && RetiredAtSimTime >= 0f && cursorSimTime < RetiredAtSimTime - 0.005f)
        {
            // Losslessly restore the C4 charge back onto its intact surface as time rewinds!
            IsDetonated = false;
            IsCountdownActive = false;
            _pendingForceDetonation = false;
            RetiredAtSimTime = -1f;
            _isFallingFree = false;
            _freeVelocity = Vector3.Zero;
            _spawnGraceSec = 0.16f;
            Visible = true;
            _ledLight.Visible = true;
            if (GodotObject.IsInstanceValid(_impactSensor))
                _impactSensor.SetDeferred(Area3D.PropertyName.Monitoring, true);

            if (_hostRigidBody != null && GodotObject.IsInstanceValid(_hostRigidBody) && _hostRigidBody.IsInsideTree())
            {
                GlobalTransform = _hostRigidBody.GlobalTransform * _localAttachTransform;
                _prevHostLinearVel = _hostRigidBody.LinearVelocity;
                _hasPrevHostVel = true;
            }
            else
            {
                GlobalTransform = _initialWorldTransform;
                if (SandboxServices.Instance?.Structural is IVoxelSandboxEngine voxel
                    && voxel.IsStaticVoxelSolidAt(_anchorVoxelSamplePos))
                {
                    _anchoredToStaticVoxel = true;
                }
            }
            _prevWorldPos = GlobalPosition;
        }
        else if (!IsDetonated)
        {
            Visible = true;
            if (_hostRigidBody != null && GodotObject.IsInstanceValid(_hostRigidBody) && _hostRigidBody.IsInsideTree())
                GlobalTransform = _hostRigidBody.GlobalTransform * _localAttachTransform;
        }
    }
}
