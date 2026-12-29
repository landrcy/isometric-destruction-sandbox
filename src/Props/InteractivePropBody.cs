using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Shared RigidBody3D base for all Layer-5 Interactive Props (Explosive Barrels,
/// Pressurized Fuel Tanks, Heavy Drop-Weights). Handles TimeRewind registration,
/// void-fall parking below Y = -40m, safe physics contact tracking, and blueprint export.
/// </summary>
public abstract partial class InteractivePropBody : RigidBody3D
{
    public int PropBodyId { get; private set; }
    public string PropId { get; protected set; } = string.Empty;
    public PropSpec Spec { get; protected set; } = null!;
    public float CurrentHp { get; protected set; }
    public float AccumulatedHeat { get; protected set; }
    public bool IsDetonated { get; protected set; }
    public bool IsParkedInVoid { get; protected set; }

    protected PropManager? OwnerManager { get; private set; }
    protected Node3D VisualPivot { get; private set; } = null!;
    protected List<StandardMaterial3D> EmissiveMaterials { get; } = new();

    protected Vector3 PrevLinearVelocity;
    protected float AudioCooldown;
    protected bool IsRegisteredWithRewind;
    private bool _triggeredEdgeDigitize;

    public void Initialize(PropManager manager, int bodyId, PropSpec spec, Vector3 baseWorldPos, float rotDeg)
    {
        OwnerManager = manager;
        PropBodyId = bodyId;
        Spec = spec;
        PropId = spec.Id;
        CurrentHp = spec.BaseHp;
        Name = $"{spec.Id}_{bodyId}";

        CollisionLayer = PhysicsLayers.InteractiveProp;
        CollisionMask = PhysicsLayers.PropCollideMask;
        ContactMonitor = true;
        MaxContactsReported = 8;
        CanSleep = true;
        Mass = MathF.Max(1.0f, spec.Mass);
        LinearDamp = 0.08f;
        AngularDamp = 0.14f;

        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.72f,
            Bounce = 0.14f
        };

        // Spawn centered cleanly above the requested bottom-center baseWorldPos
        GlobalPosition = baseWorldPos + new Vector3(0f, spec.Height * 0.5f + 0.015f, 0f);
        RotationDegrees = new Vector3(0f, rotDeg, 0f);

        VisualPivot = new Node3D { Name = "VisualPivot" };
        AddChild(VisualPivot);

        BuildColliderAndVisuals();
        RegisterWithRewind();
    }

    protected abstract void BuildColliderAndVisuals();

    protected void RegisterWithRewind()
    {
        if (IsRegisteredWithRewind) return;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind != null)
        {
            rewind.RegisterTrackedBody(PropBodyId, this, $"prop:{PropId}");
            IsRegisteredWithRewind = true;
        }
    }

    public override void _ExitTree()
    {
        if (IsRegisteredWithRewind)
        {
            SandboxServices.Instance?.TimeRewind?.UnregisterTrackedBody(PropBodyId);
            IsRegisteredWithRewind = false;
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        if (AudioCooldown > 0f)
            AudioCooldown = MathF.Max(0f, AudioCooldown - dt);

        if (!IsRegisteredWithRewind)
            RegisterWithRewind();

        bool isRewinding = SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false;
        if (isRewinding)
        {
            if (IsParkedInVoid && Visible && GlobalPosition.Y > -38.0f)
                IsParkedInVoid = false;
            if (_triggeredEdgeDigitize && GlobalPosition.Y > -1.0f)
                _triggeredEdgeDigitize = false;
            return;
        }

        // Hologram dissolve edge digitize burst when a prop rolls off the floating concrete slab
        if (!_triggeredEdgeDigitize && !IsDetonated && !IsParkedInVoid)
        {
            var plate = SandboxServices.Instance?.TestbedPlate;
            float halfPlate = (plate?.SizeMeters ?? 64) * 0.5f;
            float maxXZ = MathF.Max(MathF.Abs(GlobalPosition.X), MathF.Abs(GlobalPosition.Z));
            if (maxXZ > halfPlate - 0.5f && GlobalPosition.Y < 1.2f)
            {
                _triggeredEdgeDigitize = true;
                plate?.SpawnDigitizeEffect(GlobalPosition, Math.Clamp(Spec.Height * 0.85f, 0.85f, 1.8f));
            }
        }

        // Void-fall parking (matches TimeRewind 15s grace buffer instead of immediate QueueFree)
        if (!IsDetonated && !IsParkedInVoid && GlobalPosition.Y < -40.0f)
        {
            IsParkedInVoid = true;
            var rewind = SandboxServices.Instance?.TimeRewind;
            if (rewind != null)
            {
                rewind.ParkVoidBody(PropBodyId, this);
            }
            else
            {
                OwnerManager?.NotifyPropRemoved(this);
                QueueFree();
            }
            return;
        }

        // Cool down mild non-ignited heat slowly over time
        if (AccumulatedHeat > 0f && !IsDetonated)
            AccumulatedHeat = MathF.Max(0f, AccumulatedHeat - dt * 0.14f);

        TickPropPhysics(dt);
    }

    protected virtual void TickPropPhysics(float dt) { }

    /// <summary>
    /// Silently erases this prop inside an Antimatter singularity without detonating it,
    /// parking it cleanly in the 15-second Time Rewind buffer so rewind restores it intact.
    /// </summary>
    public void AnnihilateSilently()
    {
        if (IsDetonated || IsParkedInVoid) return;

        IsParkedInVoid = true;
        var rewind = SandboxServices.Instance?.TimeRewind;
        if (rewind != null)
        {
            rewind.ParkVoidBody(PropBodyId, this);
        }
        else
        {
            OwnerManager?.NotifyPropRemoved(this);
            QueueFree();
        }
    }

    public virtual void ApplyBlast(BlastEvent blast)
    {
        if (IsDetonated || IsParkedInVoid) return;

        Vector3 origin = PropPhysicsUtil.ToGodot(blast.WorldOrigin);
        Vector3 delta = GlobalPosition - origin;
        float dist = delta.Length();
        float reach = blast.Radius * 1.45f;
        if (dist > reach || reach <= 0.001f)
            return;

        float falloff = Math.Clamp(1.0f - (dist / reach), 0.0f, 1.0f);
        Vector3 dir = dist > 0.05f ? delta / dist : Vector3.Up;
        Vector3 impulse = (dir + Vector3.Up * 0.35f).Normalized() * (blast.Impulse * falloff * 0.85f);
        Sleeping = false;
        ApplyCentralImpulse(impulse);

        float dmg = blast.StructuralDamage * falloff * 0.85f;
        ApplyDamage(dmg, impulse, GlobalPosition);

        if (blast.FireSplashRadius > 0.1f && dist <= blast.FireSplashRadius * 1.15f)
        {
            float heatFalloff = Math.Clamp(1.0f - dist / (blast.FireSplashRadius * 1.15f), 0.1f, 1.0f);
            ApplyHeat(1.25f * heatFalloff, origin);
        }
    }

    public virtual void ApplyHeat(float heatAmount, Vector3 heatSourcePos)
    {
        if (IsDetonated || IsParkedInVoid || heatAmount <= 0f) return;
        AccumulatedHeat += heatAmount;
    }

    public virtual void ApplyDamage(float damage, Vector3 impulse, Vector3 hitPos)
    {
        if (IsDetonated || IsParkedInVoid || damage <= 0f) return;
        CurrentHp -= damage;
    }

    protected void SetVisualEmissive(Color emissionColor, float energy)
    {
        foreach (var mat in EmissiveMaterials)
        {
            if (mat == null) continue;
            mat.EmissionEnabled = energy > 0.01f;
            mat.Emission = emissionColor;
            mat.EmissionEnergyMultiplier = energy;
        }
    }

    protected void PlayMetalImpactAudio(string bank, Vector3 worldPos, float energy, bool isShatter = false)
    {
        if (AudioCooldown > 0f) return;
        AudioCooldown = 0.11f;
        SandboxServices.Instance?.Audio?.PlayImpact(
            new ImpactAudioEvent(bank, PropPhysicsUtil.ToSys(worldPos), energy, isShatter)
        );
    }

    public virtual BlueprintPropEntry ToBlueprintEntry()
    {
        Vector3 basePos = GlobalPosition - new Vector3(0f, Spec.Height * 0.5f, 0f);
        return new BlueprintPropEntry
        {
            Pos = [MathF.Round(basePos.X, 3), MathF.Round(basePos.Y, 3), MathF.Round(basePos.Z, 3)],
            RotDeg = MathF.Round(RotationDegrees.Y, 1),
            Prop = PropId
        };
    }

    protected void FinalizeDetonationCleanup()
    {
        IsDetonated = true;
        CollisionLayer = 0;
        CollisionMask = 0;
        Freeze = true;
        Visible = false;
        OwnerManager?.NotifyPropRemoved(this);
        QueueFree();
    }
}
