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

    private IDemolitionTool? _activeHandler;
    private PropManager? _boundPropManager;

    public C4Tool C4 => _c4Tool;
    public int ArmedC4Count => _c4Tool?.ArmedCount ?? 0;
    public event Action<int>? ArmedC4CountChanged;

    public override void _Ready()
    {
        Name = "ToolController";
        Instance = this;
        AddToGroup("tool_controller");
        AddToGroup("c4_detonator");

        _cannonTool = new CannonTool();
        _c4Tool = new C4Tool();
        _wreckingBallTool = new WreckingBallTool();
        _godHandTool = new GodHandTool();
        _waterTool = new WaterTool();
        _dropWeightTool = new DropWeightTool();

        RegisterTool(_cannonTool);
        RegisterTool(_c4Tool);
        RegisterTool(_wreckingBallTool);
        RegisterTool(_godHandTool);
        RegisterTool(_waterTool);
        RegisterTool(_dropWeightTool);

        _c4Tool.ArmedCountChanged += OnC4CountChanged;

        var services = SandboxServices.Instance;
        if (services != null)
        {
            services.ModeChanged += OnModeChanged;
            services.ToolChanged += OnToolChanged;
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
        ArmedC4CountChanged?.Invoke(count);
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

    private void SyncActiveTool(SandboxMode mode, ToolKind kind)
    {
        IDemolitionTool? next = (mode == SandboxMode.Tool && _tools.TryGetValue(kind, out var t))
            ? t
            : null;

        if (ReferenceEquals(_activeHandler, next))
            return;

        _activeHandler?.OnDeactivated();
        _activeHandler = next;
        _activeHandler?.OnActivated();
    }

    public void DetonateC4() => _c4Tool?.DetonateAll();
    public void DetonateAll() => _c4Tool?.DetonateAll();

    public void ClearAllToolState()
    {
        foreach (var tool in _tools.Values)
            tool.ClearActiveState();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        var services = SandboxServices.Instance;
        if (services == null) return;

        // Global tactical C4 detonation works regardless of active mode/tool
        if (@event.IsActionPressed("detonate_c4"))
        {
            if (_c4Tool.ArmedCount > 0)
            {
                _c4Tool.DetonateAll();
                GetViewport().SetInputAsHandled();
            }
            return;
        }

        if (services.ActiveMode != SandboxMode.Tool)
            return;

        // Quick-select demolition tools 1..6 when in Tool mode
        if (@event is InputEventKey key && key.Pressed && !key.Echo && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
            ToolKind? hotkeyTool = key.Keycode switch
            {
                Key.Key1 => ToolKind.Cannon,
                Key.Key2 => ToolKind.RemoteC4,
                Key.Key3 => ToolKind.WreckingBall,
                Key.Key4 => ToolKind.GodHand,
                Key.Key5 => ToolKind.WaterTool,
                Key.Key6 => ToolKind.DropWeight,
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

        // Always tick planted C4 LEDs and staggered detonation timers regardless of active mode
        _c4Tool.TickPlantedCharges(dt);

        var services = SandboxServices.Instance;
        if (services == null || services.ActiveMode != SandboxMode.Tool || _activeHandler == null)
            return;

        Camera3D? cam = ResolveActiveCamera();
        if (cam == null) return;

        bool pointerOverUi = GetViewport().GuiGetHoveredControl() != null;
        _activeHandler.Tick(dt, cam, pointerOverUi);
    }

    public override void _PhysicsProcess(double delta)
    {
        var services = SandboxServices.Instance;
        if (services == null || services.ActiveMode != SandboxMode.Tool || _activeHandler == null)
            return;

        Camera3D? cam = ResolveActiveCamera();
        if (cam == null) return;

        bool pointerOverUi = GetViewport().GuiGetHoveredControl() != null;
        _activeHandler.TickPhysics((float)delta, cam, pointerOverUi);
    }

    private Camera3D? ResolveActiveCamera()
    {
        return SandboxServices.Instance?.Camera?.Camera ?? GetViewport()?.GetCamera3D();
    }
}
