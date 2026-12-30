using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Manages spawning, tracking, blast/heat dispatching, blueprint export, and cleanup
/// of all Interactive Props (Explosive Barrels, Pressurized Fuel Tanks, Heavy Drop-Weights).
/// Registers itself as SandboxServices.Instance.Props in _Ready().
/// </summary>
public partial class PropManager : Node3D, IPropManager
{
    private readonly List<InteractivePropBody> _props = new();
    private Node3D? _vfxContainer;

    public event Action? PropsCleared;

    public int ActivePropCount
    {
        get
        {
            PruneDeadProps();
            return _props.Count;
        }
    }

    public override void _Ready()
    {
        Name = "PropManager";
        _vfxContainer = new Node3D
        {
            Name = "PropBlastVfx",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_vfxContainer);

        if (SandboxServices.Instance != null)
            SandboxServices.Instance.Props = this;
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance?.Props == this)
            SandboxServices.Instance.Props = null;
    }

    public Node3D SpawnProp(string propId, Vector3 worldPos, float rotDeg = 0f)
    {
        var catalog = SandboxServices.Instance?.Catalog ?? SandboxDataCatalog.CreateDefaults();
        PropSpec spec = catalog.GetProp(propId);
        int bodyId = PropPhysicsUtil.AllocatePropBodyId();

        InteractivePropBody prop = spec.Id.ToLowerInvariant() switch
        {
            "fuel_tank" => new FuelTankBody(),
            "drop_weight" or "metal_anvil" => new VoxelAnvilBody(),
            _ => new ExplosiveBarrelBody()
        };

        AddChild(prop);
        prop.Initialize(this, bodyId, spec, worldPos, rotDeg);
        _props.Add(prop);

        string payload = FormattableString.Invariant(
            $"{{\"prop\":\"{spec.Id}\",\"pos\":[{worldPos.X:F3},{worldPos.Y:F3},{worldPos.Z:F3}],\"rot_deg\":{rotDeg:F1}}}"
        );
        SandboxServices.Instance?.TimeRewind?.RecordDiscreteEvent(RewindEventKind.PropSpawned, bodyId, payload);

        return prop;
    }

    public void ApplyBlastToProps(BlastEvent blast)
    {
        PruneDeadProps();
        // Snapshot list so chain-reaction detonations mutating _props remain safe
        var snapshot = _props.ToArray();
        foreach (var prop in snapshot)
        {
            if (GodotObject.IsInstanceValid(prop) && !prop.IsDetonated && !prop.IsParkedInVoid)
                prop.ApplyBlast(blast);
        }
    }

    public void ApplyHeatToProps(Vector3 worldPos, float radius, float heat)
    {
        if (radius <= 0.01f || heat <= 0f) return;
        PruneDeadProps();

        var snapshot = _props.ToArray();
        foreach (var prop in snapshot)
        {
            if (!GodotObject.IsInstanceValid(prop) || prop.IsDetonated || prop.IsParkedInVoid)
                continue;

            float dist = prop.GlobalPosition.DistanceTo(worldPos);
            if (dist <= radius)
            {
                float falloff = Math.Clamp(1.0f - (dist / radius), 0.1f, 1.0f);
                prop.ApplyHeat(heat * falloff, worldPos);
            }
        }
    }

    public int AnnihilatePropsInRadius(Vector3 worldPos, float radius)
    {
        if (radius <= 0.05f) return 0;
        PruneDeadProps();

        int erased = 0;
        float reach = radius + 0.45f;
        var snapshot = _props.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            InteractivePropBody prop = snapshot[i];
            if (!GodotObject.IsInstanceValid(prop) || prop.IsDetonated || prop.IsParkedInVoid)
                continue;

            if (prop.GlobalPosition.DistanceTo(worldPos) <= reach)
            {
                prop.AnnihilateSilently();
                erased++;
            }
        }

        return erased;
    }

    public int ApplyAntimatterGravityPullToProps(Vector3 worldPos, float eatRadius, float pullRadius, float pullStrength, float dt)
    {
        if (dt <= 0f || (eatRadius <= 0.05f && pullStrength <= 0.01f))
            return 0;

        PruneDeadProps();
        int affected = 0;
        var originSys = new System.Numerics.Vector3(worldPos.X, worldPos.Y, worldPos.Z);
        var snapshot = _props.ToArray();

        for (int i = 0; i < snapshot.Length; i++)
        {
            InteractivePropBody prop = snapshot[i];
            if (!GodotObject.IsInstanceValid(prop) || prop.IsDetonated || prop.IsParkedInVoid)
                continue;

            Vector3 pos = prop.GlobalPosition;
            float dist = pos.DistanceTo(worldPos);

            // Anything physically touching the live pitch-black sphere gets silently erased on contact!
            if (eatRadius > 0.08f && dist <= eatRadius + 0.45f)
            {
                prop.AnnihilateSilently();
                affected++;
                continue;
            }

            if (pullStrength <= 0.01f || dist > pullRadius)
                continue;

            // Strong heavy steel props (e.g., 3.5t Forged Metal Anvils) resist gravitational suction!
            if (prop.PropId == "drop_weight" || prop.Mass >= 600.0f)
                continue;

            var accelSys = DestructionSandbox.Tools.AntimatterMath.ComputeGravityPullAcceleration(
                new System.Numerics.Vector3(pos.X, pos.Y, pos.Z),
                originSys,
                pullRadius,
                pullStrength,
                maxAccelMps2: 46.0f);
            if (accelSys.LengthSquared() <= 1e-4f)
                continue;

            prop.Sleeping = false;
            Vector3 toVoidDir = dist > 1e-3f ? (worldPos - pos) / dist : Vector3.Up;
            Vector3 vel = prop.LinearVelocity;
            float inwardSpeed = vel.Dot(toVoidDir);
            Vector3 tangentVel = vel - toVoidDir * inwardSpeed;

            Vector3 accel = new(accelSys.X, accelSys.Y, accelSys.Z);
            if (inwardSpeed > 11.0f)
                accel -= toVoidDir * ((inwardSpeed - 11.0f) * 6.0f);
            else if (inwardSpeed < 0f)
                accel -= toVoidDir * (inwardSpeed * 4.8f * pullStrength);
            accel -= tangentVel * (3.2f * pullStrength);

            prop.ApplyCentralImpulse(accel * prop.Mass * dt);
            Vector3 tumbleAxis = (worldPos - pos).Cross(Vector3.Up);
            if (tumbleAxis.LengthSquared() > 1e-4f)
                prop.ApplyTorqueImpulse(tumbleAxis.Normalized() * (prop.Mass * 0.55f * pullStrength * dt));
            affected++;
        }

        return affected;
    }

    public List<BlueprintPropEntry> ExportProps()
    {
        PruneDeadProps();
        var result = new List<BlueprintPropEntry>(_props.Count);
        foreach (var prop in _props)
        {
            if (!GodotObject.IsInstanceValid(prop) || prop.IsDetonated || prop.IsParkedInVoid)
                continue;
            if (prop.GlobalPosition.Y < -10.0f)
                continue;
            result.Add(prop.ToBlueprintEntry());
        }
        return result;
    }

    public void ClearProps()
    {
        var rewind = SandboxServices.Instance?.TimeRewind;
        foreach (var prop in _props)
        {
            if (GodotObject.IsInstanceValid(prop))
            {
                rewind?.UnregisterTrackedBody(prop.PropBodyId);
                prop.QueueFree();
            }
        }
        _props.Clear();

        if (_vfxContainer != null)
        {
            foreach (Node child in _vfxContainer.GetChildren())
                child.QueueFree();
        }

        PropsCleared?.Invoke();
    }

    public void NotifyPropRemoved(InteractivePropBody prop)
    {
        _props.Remove(prop);
    }

    public void SpawnBlastFlash(Vector3 worldPos, float radius, Color coreColor)
    {
        PropPhysicsUtil.SpawnBlastFlashVfx(_vfxContainer ?? this, worldPos, radius, coreColor);
    }

    /// <summary>
    /// Crushes active Stage 1/2/3 shards and settled static rubble directly underneath a heavy
    /// prop impact footprint (e.g., 1400 kg Drop-Weight slam) down into crumbs and pure dust.
    /// </summary>
    public int CrushDebrisUnderFootprint(
        Vector3 worldPos,
        float radius,
        float damage,
        float impulseForce,
        bool allowInstantPulverize = false)
    {
        var structural = SandboxServices.Instance?.Structural;
        if (structural == null || radius <= 0.01f || damage <= 0f)
            return 0;

        return structural.ApplyDamageToDebrisAt(worldPos, radius, damage, impulseForce, allowInstantPulverize);
    }

    private void PruneDeadProps()
    {
        for (int i = _props.Count - 1; i >= 0; i--)
        {
            var p = _props[i];
            if (p == null || !GodotObject.IsInstanceValid(p) || p.IsQueuedForDeletion())
                _props.RemoveAt(i);
        }
    }
}
