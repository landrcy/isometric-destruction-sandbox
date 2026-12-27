using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Props;
using Godot;

namespace DestructionSandbox.Tools;

/// <summary>
/// Tool 2: Tactical Remote C4 Demolition Charges.
/// Sticks glowing blinking C4 satchels directly onto any structural surface (Layer 2/3/5 + Baseplate),
/// tracks moving dynamic host bodies (rolling props or tipping islands), plays Audio.PlayC4Beep,
/// and triggers sequential (0.16s stagger) or simultaneous detonations on G / DetonateAll().
/// </summary>
public partial class C4Tool : Node3D, IDemolitionTool
{
    public ToolKind Kind => ToolKind.RemoteC4;

    private readonly List<PlantedC4Charge> _charges = new();
    private Node3D _chargesContainer = null!;
    private Node3D _ghostPreview = null!;
    private bool _isActive;

    public int ArmedCount
    {
        get
        {
            PruneCharges();
            int count = 0;
            foreach (var c in _charges)
                if (!c.IsDetonated) count++;
            return count;
        }
    }

    public event Action<int>? ArmedCountChanged;

    public override void _Ready()
    {
        Name = "C4Tool";
        _chargesContainer = new Node3D { Name = "PlantedC4Charges" };
        AddChild(_chargesContainer);

        _ghostPreview = BuildGhostSatchel();
        _ghostPreview.Visible = false;
        AddChild(_ghostPreview);
    }

    private static Node3D BuildGhostSatchel()
    {
        var root = new Node3D { Name = "C4GhostPreview" };
        var mat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.22f, 0.88f, 0.96f, 0.50f),
            EmissionEnabled = true,
            Emission = new Color(0.18f, 0.85f, 0.98f),
            EmissionEnergyMultiplier = 1.2f
        };

        var pack = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.42f, 0.14f, 0.28f) },
            Position = new Vector3(0f, 0.07f, 0f),
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        root.AddChild(pack);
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

    public void ClearActiveState()
    {
        foreach (var c in _charges)
        {
            if (GodotObject.IsInstanceValid(c))
                c.QueueFree();
        }
        _charges.Clear();
        _ghostPreview.Visible = false;
        NotifyCountChanged();
    }

    public void HandleInput(InputEvent @event, Camera3D camera, bool pointerOverUi)
    {
        if (!_isActive || pointerOverUi) return;

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                TryPlaceC4(camera, mb.Position);
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                TryDisarmNearestC4(camera, mb.Position);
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

        Vector2 mousePos = GetViewport().GetMousePosition();
        if (ToolRaycastUtil.TryRaycast(camera, mousePos, PhysicsLayers.C4Attachable, out RaycastHit hit))
        {
            _ghostPreview.Visible = true;
            _ghostPreview.GlobalTransform = new Transform3D(
                ToolRaycastUtil.BuildBasisFromUpNormal(hit.Normal),
                hit.Position + hit.Normal.Normalized() * 0.015f
            );
        }
        else
        {
            _ghostPreview.Visible = false;
        }
    }

    public void TickPhysics(float dt, Camera3D camera, bool pointerOverUi) { }

    /// <summary>
    /// Called every frame by ToolController regardless of active tool/mode so blinking LEDs
    /// and sequential detonation countdowns always progress smoothly.
    /// </summary>
    public void TickPlantedCharges(float dt)
    {
        if (_charges.Count == 0) return;

        bool anyRemoved = false;
        for (int i = _charges.Count - 1; i >= 0; i--)
        {
            var charge = _charges[i];
            if (charge == null || !GodotObject.IsInstanceValid(charge) || charge.IsDetonated)
            {
                _charges.RemoveAt(i);
                anyRemoved = true;
                continue;
            }

            charge.TickCharge(dt);
            if (charge.IsDetonated)
            {
                _charges.RemoveAt(i);
                anyRemoved = true;
            }
        }

        if (anyRemoved)
            NotifyCountChanged();
    }

    private void TryPlaceC4(Camera3D camera, Vector2 screenPos)
    {
        if (!ToolRaycastUtil.TryRaycast(camera, screenPos, PhysicsLayers.C4Attachable, out RaycastHit hit))
            return;

        Transform3D worldXf = new Transform3D(
            ToolRaycastUtil.BuildBasisFromUpNormal(hit.Normal),
            hit.Position + hit.Normal.Normalized() * 0.012f
        );

        Node3D? hostNode = hit.Collider as Node3D;
        var charge = new PlantedC4Charge();
        _chargesContainer.AddChild(charge);
        charge.Attach(worldXf, hostNode, _chargesContainer);
        _charges.Add(charge);

        SandboxServices.Instance?.Audio?.PlayC4Beep(hit.Position);
        NotifyCountChanged();
    }

    private void TryDisarmNearestC4(Camera3D camera, Vector2 screenPos)
    {
        PruneCharges();
        if (_charges.Count == 0) return;

        PlantedC4Charge? target = null;
        if (ToolRaycastUtil.TryAimWorldPoint(camera, screenPos, PhysicsLayers.SolidWorld, out Vector3 aimPos, out _, out _))
        {
            float bestDist = 3.2f;
            foreach (var c in _charges)
            {
                if (c.IsCountdownActive || c.IsDetonated) continue;
                float d = c.GlobalPosition.DistanceTo(aimPos);
                if (d < bestDist)
                {
                    bestDist = d;
                    target = c;
                }
            }
        }

        // Fall back to disarming the most recently planted armed charge
        if (target == null)
        {
            for (int i = _charges.Count - 1; i >= 0; i--)
            {
                if (!_charges[i].IsCountdownActive && !_charges[i].IsDetonated)
                {
                    target = _charges[i];
                    break;
                }
            }
        }

        if (target != null)
        {
            _charges.Remove(target);
            target.QueueFree();
            SandboxServices.Instance?.Audio?.PlayUiClick(0.78f);
            NotifyCountChanged();
        }
    }

    /// <summary>
    /// Idempotent detonation trigger: pressing G or clicking the HUD Detonate badge arms
    /// all currently un-triggered C4 charges with either 0.16s sequential stagger or simultaneous blast.
    /// </summary>
    public void DetonateAll()
    {
        PruneCharges();
        var cfg = SandboxServices.Instance?.Catalog?.Tools?.C4 ?? new C4Config();

        int sequenceIndex = 0;
        bool triggeredAny = false;

        foreach (var charge in _charges)
        {
            if (charge.IsDetonated || charge.IsCountdownActive)
                continue;

            float delay = cfg.SequentialDetonation
                ? sequenceIndex * MathF.Max(0.02f, cfg.SequentialDelaySec)
                : 0.0f;

            charge.ArmDetonation(delay, cfg);
            sequenceIndex++;
            triggeredAny = true;
        }

        if (triggeredAny)
        {
            SandboxServices.Instance?.Audio?.PlayUiClick(1.35f);
        }
    }

    private void PruneCharges()
    {
        for (int i = _charges.Count - 1; i >= 0; i--)
        {
            var c = _charges[i];
            if (c == null || !GodotObject.IsInstanceValid(c) || c.IsQueuedForDeletion() || c.IsDetonated)
                _charges.RemoveAt(i);
        }
    }

    private void NotifyCountChanged()
    {
        ArmedCountChanged?.Invoke(ArmedCount);
    }
}

/// <summary>
/// A single planted C4 charge stuck onto a static or dynamic surface, with blinking LED beacon.
/// </summary>
public partial class PlantedC4Charge : Node3D
{
    private Node3D? _hostNode;
    private Transform3D _localAttachTransform;
    private Node? _vfxParent;

    private StandardMaterial3D _ledMat = null!;
    private OmniLight3D _ledLight = null!;
    private float _blinkElapsed;
    private bool _beepedPreBlast;

    private C4Config? _detonateCfg;
    private float _countdownRemaining;

    public bool IsCountdownActive { get; private set; }
    public bool IsDetonated { get; private set; }

    public void Attach(Transform3D worldTransform, Node3D? hostNode, Node vfxParent)
    {
        GlobalTransform = worldTransform;
        _hostNode = hostNode;
        _vfxParent = vfxParent;

        if (_hostNode != null && GodotObject.IsInstanceValid(_hostNode))
            _localAttachTransform = _hostNode.GlobalTransform.AffineInverse() * worldTransform;

        BuildVisuals();
    }

    private void BuildVisuals()
    {
        var packMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.24f, 0.27f, 0.22f),
            Roughness = 0.65f,
            Metallic = 0.18f
        };

        var strapMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.12f, 0.13f, 0.15f),
            Roughness = 0.50f,
            Metallic = 0.55f
        };

        // Main demolition charge pack
        AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.42f, 0.13f, 0.28f) },
            Position = new Vector3(0f, 0.065f, 0f),
            MaterialOverride = packMat
        });

        // Metallic mounting strap across center
        AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.10f, 0.15f, 0.30f) },
            Position = new Vector3(0f, 0.075f, 0f),
            MaterialOverride = strapMat
        });

        // Glowing blinking detonator LED
        _ledMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1.0f, 0.18f, 0.14f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.14f, 0.10f),
            EmissionEnergyMultiplier = 3.5f
        };

        AddChild(new MeshInstance3D
        {
            Mesh = new SphereMesh { Radius = 0.055f, Height = 0.11f, RadialSegments = 10, Rings = 6 },
            Position = new Vector3(0.12f, 0.15f, 0f),
            MaterialOverride = _ledMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });

        _ledLight = new OmniLight3D
        {
            Position = new Vector3(0.12f, 0.22f, 0f),
            LightColor = new Color(1.0f, 0.16f, 0.12f),
            LightEnergy = 1.6f,
            OmniRange = 2.6f,
            ShadowEnabled = false
        };
        AddChild(_ledLight);
    }

    public void ArmDetonation(float delaySec, C4Config cfg)
    {
        if (IsDetonated || IsCountdownActive) return;
        IsCountdownActive = true;
        _countdownRemaining = MathF.Max(0f, delaySec);
        _detonateCfg = cfg;
        _beepedPreBlast = false;
    }

    public void TickCharge(float dt)
    {
        if (IsDetonated) return;

        // Follow attached moving prop or tipping structural island
        if (_hostNode != null && GodotObject.IsInstanceValid(_hostNode) && _hostNode.IsInsideTree())
        {
            GlobalTransform = _hostNode.GlobalTransform * _localAttachTransform;
        }

        _blinkElapsed += dt;

        // Blink LED cleanly (2.2 Hz idle, 15 Hz rapid strobe when detonating)
        float freq = IsCountdownActive ? 15.0f : 2.2f;
        bool on = MathF.Sin(_blinkElapsed * freq * MathF.Tau) > 0.0f;

        Color col = IsCountdownActive
            ? (on ? new Color(1.0f, 0.92f, 0.35f) : new Color(1.0f, 0.12f, 0.08f))
            : (on ? new Color(1.0f, 0.16f, 0.12f) : new Color(0.32f, 0.06f, 0.05f));

        _ledMat.AlbedoColor = col;
        _ledMat.Emission = col;
        _ledMat.EmissionEnergyMultiplier = on ? (IsCountdownActive ? 7.0f : 4.0f) : 0.4f;
        _ledLight.LightColor = col;
        _ledLight.LightEnergy = on ? (IsCountdownActive ? 3.2f : 1.4f) : 0.05f;

        if (!IsCountdownActive)
            return;

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
            return;

        _countdownRemaining -= dt;
        if (!_beepedPreBlast && _countdownRemaining <= 0.12f && _countdownRemaining > 0.01f)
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
        IsDetonated = true;

        var cfg = _detonateCfg ?? SandboxServices.Instance?.Catalog?.Tools?.C4 ?? new C4Config();
        Vector3 pos = GlobalPosition;

        if (_hostNode != null && GodotObject.IsInstanceValid(_hostNode) && PropPhysicsUtil.IsVoronoiShardCollider(_hostNode))
        {
            SandboxServices.Instance?.Structural?.ApplyDamageToShardBody(
                _hostNode,
                pos,
                cfg.StructuralDamage * 1.4f,
                Math.Clamp(cfg.BlastImpulse * 0.45f, 55f, 300f)
            );
        }

        if (_vfxParent != null && GodotObject.IsInstanceValid(_vfxParent))
            PropPhysicsUtil.SpawnBlastFlashVfx(_vfxParent, pos, cfg.BlastRadius, new Color(1.0f, 0.76f, 0.28f));

        SandboxServices.Instance?.TriggerBlast(new BlastEvent(
            PropPhysicsUtil.ToSys(pos),
            cfg.BlastRadius,
            cfg.BlastImpulse,
            cfg.StructuralDamage,
            cfg.FireSplashRadius
        ));

        QueueFree();
    }
}
