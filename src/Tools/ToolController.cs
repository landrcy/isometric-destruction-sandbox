using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Central router for all 6 Demolition Tools (Cannon, Remote C4, Wrecking Ball,
/// God-Hand, Multi-Mode Hydraulic Water, Heavy Drop-Weight).
/// Routes pointer/keyboard input when ActiveMode == SandboxMode.Tool (ignoring fresh
/// presses over visible UI Controls), handles global G C4 detonation, and exposes
/// ArmedC4Count / DetonateAll() for MinimalSandboxHud hookup.
/// </summary>
public partial class ToolController : Node3D
{
    public static ToolController? Instance { get; private set; }

    private readonly Dictionary<ToolKind, IDemolitionTool> _tools = new();
    private CannonTool _cannonTool = null!;
    private C4Tool _c4Tool = null!;
    private WreckingBallTool _wreckingBallTool = null!;
    private GodHandTool _godHandTool = null!;
    private WaterTool _waterTool = null!;
    private DropWeightTool _dropWeightTool = null!;
    private BarrelTool _barrelTool = null!;
    private FireTool _fireTool = null!;
    private AnvilTool _anvilTool = null!;
    private DynamiteTool _dynamiteTool = null!;
    private AntimatterTool _antimatterTool = null!;
    private MolotovTool _molotovTool = null!;
    private PlasmaSawTool _plasmaSawTool = null!;
    private OrbitalIonTool _orbitalIonTool = null!;
    private CryoFreezeTool _cryoFreezeTool = null!;
    private GuidedMissileTool _guidedMissileTool = null!;
    private LaserBombTool _laserBombTool = null!;
    private ShockwaveGrenadeTool _shockwaveGrenadeTool = null!;
    private NukeTool _nukeTool = null!;
    private EarthquakeTool _earthquakeTool = null!;
    private GravityWellTool _gravityWellTool = null!;
    private SledgehammerTool _sledgehammerTool = null!;
    private InteractTool _interactTool = null!;
    private RopeTool _ropeTool = null!;
    private BalloonTool _balloonTool = null!;
    private WeldTool _weldTool = null!;
    private ThrusterTool _thrusterTool = null!;
    private MotorTool _motorTool = null!;
    private PistonTool _pistonTool = null!;
    private SpringTool _springTool = null!;
    private SculptTool _sculptTool = null!;

    private IDemolitionTool? _activeHandler;
    private PropManager? _boundPropManager;

    public C4Tool C4 => _c4Tool;
    public BarrelTool Barrels => _barrelTool;
    public FireTool Fire => _fireTool;
    public AnvilTool Anvil => _anvilTool;
    public GodHandTool GodHand => _godHandTool;
    public DynamiteTool Dynamite => _dynamiteTool;
    public AntimatterTool Antimatter => _antimatterTool;
    public MolotovTool Molotov => _molotovTool;
    public PlasmaSawTool PlasmaSaw => _plasmaSawTool;
    public OrbitalIonTool OrbitalIon => _orbitalIonTool;
    public CryoFreezeTool CryoFreeze => _cryoFreezeTool;
    public GuidedMissileTool GuidedMissile => _guidedMissileTool;
    public LaserBombTool LaserBomb => _laserBombTool;
    public ShockwaveGrenadeTool ShockwaveGrenade => _shockwaveGrenadeTool;
    public NukeTool Nuke => _nukeTool;
    public EarthquakeTool Earthquake => _earthquakeTool;
    public GravityWellTool GravityWell => _gravityWellTool;
    public SledgehammerTool Sledgehammer => _sledgehammerTool;
    public InteractTool Interact => _interactTool;
    public RopeTool Rope => _ropeTool;
    public BalloonTool Balloon => _balloonTool;
    public WeldTool Weld => _weldTool;
    public ThrusterTool Thruster => _thrusterTool;
    public MotorTool Motor => _motorTool;
    public PistonTool Piston => _pistonTool;
    public SpringTool Spring => _springTool;
    public SculptTool Sculpt => _sculptTool;
    public int ArmedC4Count => (_c4Tool?.ArmedCount ?? 0) + (_barrelTool?.PlacedBarrelCount ?? 0);
    public event Action<int>? ArmedC4CountChanged;

    public override void _Ready()
    {
        Name = "ToolController";
        ProcessMode = ProcessModeEnum.Always;
        Instance = this;
        AddToGroup("tool_controller");
        AddToGroup("c4_detonator");

        _cannonTool = new CannonTool();
        _c4Tool = new C4Tool();
        _wreckingBallTool = new WreckingBallTool();
        _godHandTool = new GodHandTool();
        _waterTool = new WaterTool();
        _dropWeightTool = new DropWeightTool();
        _barrelTool = new BarrelTool();
        _fireTool = new FireTool();
        _anvilTool = new AnvilTool();
        _dynamiteTool = new DynamiteTool();
        _antimatterTool = new AntimatterTool();
        _molotovTool = new MolotovTool();
        _plasmaSawTool = new PlasmaSawTool();
        _orbitalIonTool = new OrbitalIonTool();
        _cryoFreezeTool = new CryoFreezeTool();
        _guidedMissileTool = new GuidedMissileTool();
        _laserBombTool = new LaserBombTool();
        _shockwaveGrenadeTool = new ShockwaveGrenadeTool();
        _nukeTool = new NukeTool();
        _earthquakeTool = new EarthquakeTool();
        _gravityWellTool = new GravityWellTool();
        _sledgehammerTool = new SledgehammerTool();
        _interactTool = new InteractTool();
        _ropeTool = new RopeTool();
        _balloonTool = new BalloonTool();
        _weldTool = new WeldTool();
        _thrusterTool = new ThrusterTool();
        _motorTool = new MotorTool();
        _pistonTool = new PistonTool();
        _springTool = new SpringTool();
        _sculptTool = new SculptTool();

        RegisterTool(_cannonTool);
        RegisterTool(_c4Tool);
        RegisterTool(_wreckingBallTool);
        RegisterTool(_godHandTool);
        RegisterTool(_waterTool);
        RegisterTool(_dropWeightTool);
        RegisterTool(_barrelTool);
        RegisterTool(_fireTool);
        RegisterTool(_anvilTool);
        RegisterTool(_dynamiteTool);
        RegisterTool(_antimatterTool);
        RegisterTool(_molotovTool);
        RegisterTool(_plasmaSawTool);
        RegisterTool(_orbitalIonTool);
        RegisterTool(_cryoFreezeTool);
        RegisterTool(_guidedMissileTool);
        RegisterTool(_laserBombTool);
        RegisterTool(_shockwaveGrenadeTool);
        RegisterTool(_nukeTool);
        RegisterTool(_earthquakeTool);
        RegisterTool(_gravityWellTool);
        RegisterTool(_sledgehammerTool);
        RegisterTool(_interactTool);
        RegisterTool(_ropeTool);
        RegisterTool(_balloonTool);
        RegisterTool(_weldTool);
        RegisterTool(_thrusterTool);
        RegisterTool(_motorTool);
        RegisterTool(_pistonTool);
        RegisterTool(_springTool);
        RegisterTool(_sculptTool);

        _c4Tool.ArmedCountChanged += OnC4CountChanged;
        _barrelTool.PlacedBarrelCountChanged += OnC4CountChanged;

        var services = SandboxServices.Instance;
        if (services != null)
        {
            services.ModeChanged += OnModeChanged;
            services.ToolChanged += OnToolChanged;
            services.PlaceStateChanged += OnPlaceStateChanged;
            SyncActiveTool(services.ActiveMode, services.ActiveTool);
            TryBindPropManager();
        }
    }

    public override void _ExitTree()
    {
        if (Instance == this)
            Instance = null;

        if (_c4Tool != null)
            _c4Tool.ArmedCountChanged -= OnC4CountChanged;
        if (_barrelTool != null)
            _barrelTool.PlacedBarrelCountChanged -= OnC4CountChanged;

        if (_boundPropManager != null)
        {
            _boundPropManager.PropsCleared -= ClearAllToolState;
            _boundPropManager = null;
        }

        var services = SandboxServices.Instance;
        if (services != null)
        {
            services.ModeChanged -= OnModeChanged;
            services.ToolChanged -= OnToolChanged;
            services.PlaceStateChanged -= OnPlaceStateChanged;
        }
    }

    private void TryBindPropManager()
    {
        if (_boundPropManager != null) return;
        if (SandboxServices.Instance?.Props is PropManager pm)
        {
            _boundPropManager = pm;
            _boundPropManager.PropsCleared += ClearAllToolState;
        }
    }

    private void RegisterTool<T>(T toolNode) where T : Node3D, IDemolitionTool
    {
        AddChild(toolNode);
        _tools[toolNode.Kind] = toolNode;
    }

    private void OnC4CountChanged(int count)
    {
        ArmedC4CountChanged?.Invoke(ArmedC4Count);
    }

    private void OnModeChanged(SandboxMode mode)
    {
        var services = SandboxServices.Instance;
        if (services != null)
            SyncActiveTool(mode, services.ActiveTool);
    }

    private void OnToolChanged(ToolKind tool)
    {
        var services = SandboxServices.Instance;
        if (services != null)
            SyncActiveTool(services.ActiveMode, tool);
    }

    private void OnPlaceStateChanged()
    {
        var services = SandboxServices.Instance;
        if (services != null)
            SyncActiveTool(services.ActiveMode, services.ActiveTool);
    }

    private void SyncActiveTool(SandboxMode mode, ToolKind kind)
    {
        bool placeWeldActive = mode == SandboxMode.Build && (SandboxServices.Instance?.PlaceWeldSubMode ?? false);
        IDemolitionTool? next = placeWeldActive
            ? _weldTool
            : (mode == SandboxMode.Tool && _tools.TryGetValue(kind, out var t) ? t : null);

        if (ReferenceEquals(_activeHandler, next))
            return;

        _activeHandler?.OnDeactivated();
        _activeHandler = next;
        _activeHandler?.OnActivated();
    }

    public void DetonateC4()
    {
        _c4Tool?.DetonateAll();
        _barrelTool?.DetonateBarrels();
    }

    public void DetonateAll()
    {
        _c4Tool?.DetonateAll();
        _barrelTool?.DetonateBarrels();
    }

    public void ClearAllToolState()
    {
        foreach (var tool in _tools.Values)
            tool.ClearActiveState();
        _c4Tool?.ClearAllCharges();
        _dynamiteTool?.ClearAllSticks();
        _antimatterTool?.ClearAllActive();
        _molotovTool?.ClearAllBottles();
        _orbitalIonTool?.ClearAllStrikes();
        _cryoFreezeTool?.ClearAllCryo();
        _guidedMissileTool?.ClearAllMissiles();
        _laserBombTool?.ClearAllBombs();
        _shockwaveGrenadeTool?.ClearAllGrenades();
        _nukeTool?.ClearAllNukes();
        _earthquakeTool?.ClearAllQuakes();
        _gravityWellTool?.ClearAllWells();
        _ropeTool?.ClearAllRopes();
        _balloonTool?.ClearAllBalloons();
        _weldTool?.ClearAllWelds();
        _thrusterTool?.ClearAllThrusters();
        _motorTool?.ClearAllMotors();
        _pistonTool?.ClearAllPistons();
        _springTool?.ClearAllSprings();
    }

    /// <summary>
    /// Direct raycast smash against any broken Stage 1/2/3 shard (Layer 4) OR resting static
    /// rubble chunk lying on the baseplate/structures, letting players recursively break chunks
    /// down until nothing remains except billowing material dust.
    /// </summary>
    public bool TrySmashDebrisAtCursor(
        Camera3D camera,
        Vector2 screenPos,
        float damage = 95f,
        float impulseForce = 42f,
        float splashRadius = 1.35f,
        bool allowInstantPulverize = false)
    {
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return false;

        if (!ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 hitPos, out _, out GodotObject? collider))
            return false;

        int affected = ApplyToolDebrisImpact(
            collider as Node,
            hitPos,
            splashRadius,
            damage,
            impulseForce,
            allowInstantPulverize
        );

        if (affected > 0)
        {
            SandboxServices.Instance?.Camera?.AddTrauma(Math.Clamp(0.08f + affected * 0.025f, 0.08f, 0.24f));
            SandboxServices.Instance?.Audio?.PlayImpact(
                new ImpactAudioEvent("concrete", PropPhysicsUtil.ToSys(hitPos), Math.Clamp(damage * 0.7f, 28f, 110f), true)
            );
            return true;
        }

        return false;
    }

    /// <summary>
    /// Unified debris-shatter dispatcher shared across tools:
    /// damages an explicitly struck shard body first, then sweeps resting rubble & nearby crumbs.
    /// </summary>
    public int ApplyToolDebrisImpact(
        Node? hitBody,
        Vector3 hitWorldPos,
        float splashRadius,
        float damage,
        float impulseForce,
        bool allowInstantPulverize = false)
    {
        var structural = SandboxServices.Instance?.Structural;
        if (structural == null || damage <= 0f)
            return 0;

        int total = 0;
        bool hitShardDirectly = false;

        if (hitBody != null && PropPhysicsUtil.IsVoronoiShardCollider(hitBody))
        {
            if (structural.ApplyDamageToShardBody(hitBody, hitWorldPos, damage, impulseForce))
            {
                total++;
                hitShardDirectly = true;
            }
        }

        if (splashRadius > 0.05f)
        {
            float rad = hitShardDirectly ? splashRadius * 0.65f : splashRadius;
            float areaDmg = hitShardDirectly ? damage * 0.55f : damage;
            float areaImp = hitShardDirectly ? impulseForce * 0.55f : impulseForce;
            total += structural.ApplyDamageToDebrisAt(hitWorldPos, rad, areaDmg, areaImp, allowInstantPulverize);
        }

        return total;
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        var services = SandboxServices.Instance;
        if (services == null) return;

        // Global tactical detonation (G) detonates placed Explosive Barrels and C4
        if (@event.IsActionPressed("detonate_c4"))
        {
            int det = 0;
            if (_c4Tool.ArmedCount > 0)
            {
                _c4Tool.DetonateAll();
                det++;
            }
            det += _barrelTool.DetonateBarrels();
            if (det > 0)
            {
                GetViewport().SetInputAsHandled();
            }
            return;
        }

        bool placeWeldActive = services.ActiveMode == SandboxMode.Build && services.PlaceWeldSubMode;
        if (services.ActiveMode != SandboxMode.Tool && !placeWeldActive)
            return;

        // Quick-select focused voxel tools 1..0 (Barrel, Fire, Anvil, Water, God Hand, Dynamite, Antimatter, C4, Molotov, Plasma Saw)
        if (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
            ToolKind? hotkeyTool = key.Keycode switch
            {
                Key.Key1 => ToolKind.ExplosiveBarrel,
                Key.Key2 => ToolKind.SpawnFire,
                Key.Key3 => ToolKind.MetalAnvil,
                Key.Key4 => ToolKind.WaterTool,
                Key.Key5 => ToolKind.GodHand,
                Key.Key6 => ToolKind.Dynamite,
                Key.Key7 => ToolKind.AntimatterBomb,
                Key.Key8 => ToolKind.RemoteC4,
                Key.Key9 => ToolKind.Molotov,
                Key.Key0 => ToolKind.PlasmaSaw,
                Key.I => ToolKind.OrbitalIon,
                Key.C => ToolKind.CryoFreeze,
                Key.M => ToolKind.GuidedMissile,
                Key.L => ToolKind.LaserBomb,
                Key.K => ToolKind.ShockwaveGrenade,
                _ => null
            };
            if (hotkeyTool.HasValue)
            {
                services.SetTool(hotkeyTool.Value);
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (_activeHandler == null)
            return;

        Camera3D? cam = ResolveActiveCamera();
        if (cam == null) return;

        bool pointerOverUi = GetViewport().GuiGetHoveredControl() != null;
        // Ignore fresh pointer presses over UI controls, while still allowing active drag releases through
        if (pointerOverUi && @event is InputEventMouseButton mb && mb.Pressed)
            return;

        _activeHandler.HandleInput(@event, cam, pointerOverUi);
    }

    public override void _Process(double delta)
    {
        if (_boundPropManager == null)
            TryBindPropManager();

        float dt = (float)delta;
        var services = SandboxServices.Instance;
        bool isPaused = services?.IsPaused ?? false;

        // Drive continuous rocket thruster roar & electric motor whir audio loops (muted while frozen)
        int firingThrusters = (!isPaused && _thrusterTool != null && _thrusterTool.IsFiring)
            ? _thrusterTool.ActiveThrusterCount
            : 0;
        int spinningMotors = (!isPaused && _motorTool != null)
            ? _motorTool.ActiveSpinningMotorCount
            : 0;
        float thruster01 = firingThrusters > 0 ? Math.Clamp(0.45f + MathF.Log2(firingThrusters) * 0.24f, 0.45f, 1.0f) : 0.0f;
        float motor01 = spinningMotors > 0 ? Math.Clamp(0.36f + MathF.Log2(spinningMotors) * 0.22f, 0.36f, 0.95f) : 0.0f;
        services?.Audio?.SetContraptionAmbience(thruster01, motor01);

        // Always tick planted C4 LEDs and active superweapons while time is running
        if (!isPaused)
        {
            _c4Tool.TickPlantedCharges(dt);
            _orbitalIonTool.TickActiveStrikes(dt);
            _cryoFreezeTool.TickActiveCryo(dt);
            _guidedMissileTool.TickActiveMissiles(dt);
            _laserBombTool.TickActiveBombs(dt);
            _shockwaveGrenadeTool.TickActiveShockwaves(dt);
            _nukeTool.TickActiveNukes(dt);
            _earthquakeTool.TickActiveQuakes(dt);
            _gravityWellTool.TickActiveWells(dt);
            _sledgehammerTool.TickActiveSwings(dt);
        }

        if (services == null || services.ActiveMode != SandboxMode.Tool || _activeHandler == null)
            return;

        if ((!services.HudVisible || services.SuppressToolHoverPreviews)
            && !(_activeHandler is GodHandTool gh && gh.IsScriptedOverride)
            && !(_activeHandler is DynamiteTool dyn && dyn.IsScriptedOverride)
            && !(_activeHandler is AntimatterTool am && am.IsScriptedOverride)
            && !(_activeHandler is MolotovTool mol && mol.IsScriptedOverride)
            && !(_activeHandler is PlasmaSawTool ps && ps.IsScriptedOverride)
            && !(_activeHandler is OrbitalIonTool ion && ion.IsScriptedOverride)
            && !(_activeHandler is CryoFreezeTool cryo && cryo.IsScriptedOverride)
            && !(_activeHandler is GuidedMissileTool mis && mis.IsScriptedOverride)
            && !(_activeHandler is LaserBombTool lb && lb.IsScriptedOverride)
            && !(_activeHandler is ShockwaveGrenadeTool sg && sg.IsScriptedOverride)
            && !(_activeHandler is NukeTool nk && nk.IsScriptedOverride)
            && !(_activeHandler is EarthquakeTool eq && eq.IsScriptedOverride)
            && !(_activeHandler is GravityWellTool gw && gw.IsScriptedOverride)
            && !(_activeHandler is SledgehammerTool sl && sl.IsScriptedOverride)
            && !(_activeHandler is InteractTool it && it.IsDriving)
            && !(_activeHandler is RopeTool rp && rp.IsScriptedOverride))
        {
            _activeHandler.ClearActiveState();
            return;
        }

        Camera3D? cam = ResolveActiveCamera();
        if (cam == null) return;

        bool pointerOverUi = GetViewport().GuiGetHoveredControl() != null;
        _activeHandler.Tick(dt, cam, pointerOverUi);
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        var services = SandboxServices.Instance;
        bool isPaused = services?.IsPaused ?? false;

        // Always simulate active voxel ropes & buoyant multi-colored balloons while time is running
        if (!isPaused)
        {
            _ropeTool?.TickActiveRopesPhysics(dt);
            _balloonTool?.TickActiveBalloonsPhysics(dt);
        }

        if (services == null || services.ActiveMode != SandboxMode.Tool || _activeHandler == null)
            return;

        // While time is frozen, only non-simulating setup/sculpt tools need physics-tick hooks
        if (isPaused && _activeHandler is not SculptTool)
            return;

        Camera3D? cam = ResolveActiveCamera();
        if (cam == null) return;

        bool pointerOverUi = GetViewport().GuiGetHoveredControl() != null;
        _activeHandler.TickPhysics(dt, cam, pointerOverUi);
    }

    private Camera3D? ResolveActiveCamera()
    {
        return SandboxServices.Instance?.Camera?.Camera ?? GetViewport()?.GetCamera3D();
    }
}
