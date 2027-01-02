using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Structural;
using Godot;
using NumVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Voxel;

/// <summary>
/// Dynamic Jolt <see cref="RigidBody3D"/> representing ANY detached contiguous micro-voxel cluster —
/// from individual mortar-popped bricks, fractured brick chips, and snapped timber rafters
/// to multi-ton collapsing concrete slabs and tower sections.
///
/// Enforces:
///   - Strict Jolt zero-scale rule (NEVER scales RigidBody3D or CollisionShape3D; exact BoxShape3D sizes).
///   - High-impact secondary fracture (&gt;= 6.5 m/s on &gt;= 4 voxels after 0.25s grace) with throttled audio.
///   - Zero-Disappear Solid Persistence Policy:
///       * Islands with &gt; 6 voxels stay PERMANENTLY SOLID forever (sleeping at 0 CPU cost when at rest).
///       * ONLY tiny loose chips (&lt;= 6 voxels) softly dissolve into rising material-tinted dust over 2.2s
///         AFTER sitting undisturbed at rest for 25.0s–32.0s.
///   - Lossless 15-second Hold-Ctrl+Z Time Rewind retention (hidden for 16s after split/dissolve,
///     plus void-fall parking below Y = -40m and hologram frontier digitize bursts).
/// </summary>
public partial class VoxelIslandBody : RigidBody3D
{
    public const float VoidParkY = -18.0f;
    public const float VoidUnparkY = -16.0f;
    public const float RewindGraceRetentionSec = 16.0f;

    private static readonly PhysicsMaterial SharedGlassPhysMat = new() { Friction = 0.16f, Bounce = 0.28f };
    private static readonly PhysicsMaterial SharedWoodPhysMat = new() { Friction = 0.68f, Bounce = 0.12f };
    private static readonly PhysicsMaterial SharedMasonryPhysMat = new() { Friction = 0.68f, Bounce = 0.05f };

    public const float HardImpactMinSpeedMps = 11.5f;
    public const float LargeSlabHardImpactSpeedMps = 5.2f;
    public const int HardImpactMinVoxels = 64;
    public const int LargeSlabMinVoxels = 180;
    public const float HardImpactMinAgeSec = 0.22f;
    public const float HardImpactCooldownSec = 0.30f;
    private const float ImpactAudioCooldownSec = 0.18f;
    private const float ImpactAudioMinSpeedMps = 2.2f;
    private const float MaxInitialLinearSpeedMps = 32.0f;
    private const float MaxInitialAngularSpeedRad = 14.0f;

    private readonly struct PendingImpact
    {
        public readonly Vector3 ContactWorld;
        public readonly float SpeedMps;
        public readonly Vector3 ContactNormal;

        public PendingImpact(Vector3 contactWorld, float speedMps, Vector3 contactNormal)
        {
            ContactWorld = contactWorld;
            SpeedMps = speedMps;
            ContactNormal = contactNormal;
        }
    }

    public int IslandBodyId { get; private set; }
    public float BornSimTime { get; private set; }
    public int SplitGeneration { get; private set; }
    public VoxelCoord BoundsSize { get; private set; }
    public NumVec3 LocalComOffset { get; private set; }
    public (VoxelCoord LocalCoord, VoxelCell Cell)[] Voxels { get; private set; } =
        Array.Empty<(VoxelCoord, VoxelCell)>();
    public VoxelMaterial DominantMaterial { get; private set; }
    public bool IsTinyLooseRubble { get; private set; }
    public bool IsWholeBrickUnit { get; private set; }
    public bool FromInternalFracture { get; private set; }

    public MeshInstance3D MeshNode { get; private set; } = null!;
    public List<CollisionShape3D> ColliderPool { get; } = new(8);

    public float RestAgeSec { get; private set; }
    public float DustFadeDelaySec { get; private set; }
    public bool DissolvingToDust { get; private set; }
    public bool RetiredByDissolve { get; private set; }
    public float AgeSinceDissolveSec { get; private set; }
    public bool RetiredBySplit { get; private set; }
    public float RetiredAtSimTime { get; private set; }

    public float AgeSec { get; private set; }
    public float BoundingRadiusMeters { get; private set; }
    public bool IsVoidParked { get; private set; }
    public bool HiddenForRewind { get; private set; }
    public uint ActiveCollisionLayer { get; private set; }
    public uint ActiveCollisionMask { get; private set; }

    public bool IsRetired => RetiredByDissolve || RetiredBySplit;
    public bool IsActiveInWorld => !IsRetired && !HiddenForRewind && !IsVoidParked && Visible;
    public bool IsDrivableVehicle { get; private set; }
    public VoxelVehicleKind VehicleKind { get; private set; } = VoxelVehicleKind.None;
    public Vector3 VehicleLocalForward { get; private set; } = Vector3.Right;
    public bool IsPlayerDriving { get; set; }
    public List<Node3D>? AttachedFuelCoreProps { get; set; }

    // Living vehicle AI + suspension/light/exhaust visual state
    public bool VehicleAiEnabled { get; set; } = true;
    public Vector3 VehicleHomePos { get; private set; }
    public Vector3 VehicleHomeForward { get; private set; } = Vector3.Right;
    public float VehicleAiStunSec { get; set; }
    public float VehicleAiPauseSec { get; set; }
    public float VehicleAiTurnSec { get; set; }
    public float VehicleAiTurnDir { get; set; } = 1.0f;
    public float VehicleHalfLengthMeters { get; private set; } = 1.8f;
    public float VehicleHalfWidthMeters { get; private set; } = 0.95f;
    public Vector3 VehicleTailpipeLocalOffset { get; private set; }
    public Vector3 LastKnownWorldPos { get; private set; }
    public float VehicleAiSenseAccum { get; set; }
    public bool VehicleAiBlockedCenter { get; set; }
    public bool VehicleAiBlockedLeft { get; set; }
    public bool VehicleAiBlockedRight { get; set; }

    private Node3D? _vehicleLightsRoot;
    private StandardMaterial3D? _brakeLightMat;
    private StandardMaterial3D? _beaconLightMat;
    private float _vehicleAnimClock;
    private float _vehicleExhaustAccum;
    private float _vehiclePrevFlatSpeed;
    private float _vehicleVisualPitch;
    private float _vehicleVisualRoll;

    public int MaxAllowedSplitGeneration => Voxels.Length >= LargeSlabMinVoxels ? 2 : 1;
    public float EffectiveHardImpactSpeedMps =>
        IsDrivableVehicle
            ? 30.0f
            : (Voxels.Length >= LargeSlabMinVoxels ? LargeSlabHardImpactSpeedMps : HardImpactMinSpeedMps);
    public bool CanSecondarySplit =>
        !IsRetired &&
        !DissolvingToDust &&
        !HiddenForRewind &&
        !IsVoidParked &&
        !IsDrivableVehicle &&
        Voxels.Length >= HardImpactMinVoxels &&
        SplitGeneration < MaxAllowedSplitGeneration;

    public void ConfigureAsDrivableVehicle(VoxelVehicleKind kind, Vector3 localForward)
    {
        IsDrivableVehicle = true;
        VehicleKind = kind;
        Vector3 f = new(localForward.X, 0f, localForward.Z);
        VehicleLocalForward = f.LengthSquared() > 1e-6f ? f.Normalized() : Vector3.Right;
        VehicleHomePos = GlobalPosition;
        VehicleHomeForward = GetWorldForwardFlat();
        VehicleAiEnabled = true;
        VehicleAiStunSec = 0f;
        VehicleAiPauseSec = 0f;
        VehicleAiTurnSec = 0f;
        VehicleAiTurnDir = (IslandBodyId & 1) == 0 ? 1.0f : -1.0f;
        _vehicleAnimClock = (IslandBodyId * 1.37f) % 6.28f;

        ContinuousCd = true;
        ContactMonitor = true;
        LinearDamp = 0.08f;
        AngularDamp = 3.6f;
        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.06f,
            Bounce = 0.02f
        };

        AttachLivingVehicleAccessories();
    }

    public Vector3 GetWorldForwardFlat()
    {
        Vector3 wf = GlobalTransform.Basis * VehicleLocalForward;
        wf.Y = 0f;
        return wf.LengthSquared() > 1e-6f ? wf.Normalized() : Vector3.Right;
    }

    private void AttachLivingVehicleAccessories()
    {
        if (MeshNode == null || !GodotObject.IsInstanceValid(MeshNode))
            return;

        if (_vehicleLightsRoot != null && GodotObject.IsInstanceValid(_vehicleLightsRoot))
            _vehicleLightsRoot.QueueFree();

        Vector3 fwd = VehicleLocalForward;
        Vector3 right = fwd.Cross(Vector3.Up);
        if (right.LengthSquared() < 1e-5f) right = Vector3.Forward;
        right = right.Normalized();

        float minF = float.MaxValue, maxF = float.MinValue;
        float minR = float.MaxValue, maxR = float.MinValue;
        float minY = float.MaxValue, maxY = float.MinValue;
        Vector3 comGd = new(LocalComOffset.X, LocalComOffset.Y, LocalComOffset.Z);

        for (int i = 0; i < Voxels.Length; i++)
        {
            VoxelCoord lc = Voxels[i].LocalCoord;
            Vector3 p = new Vector3(
                (lc.X + 0.5f) * VoxelConstants.VoxelSize,
                (lc.Y + 0.5f) * VoxelConstants.VoxelSize,
                (lc.Z + 0.5f) * VoxelConstants.VoxelSize) - comGd;

            float pf = p.Dot(fwd);
            float pr = p.Dot(right);
            if (pf < minF) minF = pf; if (pf > maxF) maxF = pf;
            if (pr < minR) minR = pr; if (pr > maxR) maxR = pr;
            if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
        }

        if (minF >= maxF)
        {
            minF = -1.8f; maxF = 1.8f;
            minR = -0.9f; maxR = 0.9f;
            minY = -0.55f; maxY = 0.85f;
        }

        VehicleHalfLengthMeters = MathF.Max(1.0f, (maxF - minF) * 0.5f);
        VehicleHalfWidthMeters = MathF.Max(0.65f, (maxR - minR) * 0.5f);
        float centerR = (minR + maxR) * 0.5f;
        float lightLat = MathF.Max(0.32f, VehicleHalfWidthMeters * 0.64f);
        float bumperY = minY + MathF.Max(0.34f, (maxY - minY) * 0.30f);

        VehicleTailpipeLocalOffset = fwd * (minF - 0.14f) + right * (centerR - lightLat * 0.72f) + Vector3.Up * (minY + 0.24f);

        _vehicleLightsRoot = new Node3D { Name = "LivingVehicleVoxelLights" };
        MeshNode.AddChild(_vehicleLightsRoot);

        // Align accessories with VehicleLocalForward
        Basis alignBasis = new Basis(right, Vector3.Up, -fwd);
        var headlightMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1.0f, 0.97f, 0.84f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.94f, 0.72f),
            EmissionEnergyMultiplier = 4.2f
        };
        _brakeLightMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1.0f, 0.16f, 0.10f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.10f, 0.06f),
            EmissionEnergyMultiplier = 1.5f
        };

        var lampMesh = new BoxMesh { Size = new Vector3(0.24f, 0.15f, 0.10f) };

        foreach (float side in new[] { -1f, 1f })
        {
            Vector3 frontPos = fwd * (maxF + 0.04f) + right * (centerR + side * lightLat) + Vector3.Up * bumperY;
            _vehicleLightsRoot.AddChild(new MeshInstance3D
            {
                Name = side < 0 ? "HeadlightL" : "HeadlightR",
                Mesh = lampMesh,
                MaterialOverride = headlightMat,
                Transform = new Transform3D(alignBasis, frontPos),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            });

            Vector3 rearPos = fwd * (minF - 0.04f) + right * (centerR + side * lightLat) + Vector3.Up * bumperY;
            _vehicleLightsRoot.AddChild(new MeshInstance3D
            {
                Name = side < 0 ? "TaillightL" : "TaillightR",
                Mesh = lampMesh,
                MaterialOverride = _brakeLightMat,
                Transform = new Transform3D(alignBasis, rearPos),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            });
        }

        // Heavy Fuel Tanker gets an iconic blinking amber industrial roof beacon centered cleanly on the cab roof!
        if (VehicleKind == VoxelVehicleKind.FuelTanker)
        {
            _beaconLightMat = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                AlbedoColor = new Color(1.0f, 0.62f, 0.10f),
                EmissionEnabled = true,
                Emission = new Color(1.0f, 0.56f, 0.08f),
                EmissionEnergyMultiplier = 3.2f
            };
            Vector3 beaconPos = fwd * (maxF - 2.15f) + right * centerR + Vector3.Up * (maxY + 0.08f);
            _vehicleLightsRoot.AddChild(new MeshInstance3D
            {
                Name = "RoofHazardBeacon",
                Mesh = new BoxMesh { Size = new Vector3(0.24f, 0.18f, 0.24f) },
                MaterialOverride = _beaconLightMat,
                Transform = new Transform3D(alignBasis, beaconPos),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            });
        }
    }

    /// <summary>
    /// Animates living engine idle vibration, acceleration squat / brake dive, turn body roll,
    /// reactive crimson brake lights, tanker hazard beacon, and translucent pure-voxel exhaust puffs
    /// strictly on the child visual MeshNode (never scaling RigidBody3D or colliders).
    /// </summary>
    public void UpdateLivingVehicleVisuals(
        float dt,
        float steerInput,
        bool isBraking,
        bool isBoosting,
        IElementalFireEngine? fireEngine)
    {
        if (!IsDrivableVehicle || MeshNode == null || !GodotObject.IsInstanceValid(MeshNode))
            return;

        _vehicleAnimClock += dt;

        Vector3 flatFwd = GetWorldForwardFlat();
        Vector3 flatVel = new(LinearVelocity.X, 0f, LinearVelocity.Z);
        float fwdSpeed = flatVel.Dot(flatFwd);
        float absSpeed = MathF.Abs(fwdSpeed);
        float accel = dt > 1e-4f ? (fwdSpeed - _vehiclePrevFlatSpeed) / dt : 0f;
        _vehiclePrevFlatSpeed = fwdSpeed;

        // 1. Subtle engine idle rumble + road bounce on MeshNode.Position.Y
        float rumbleHz = isBoosting ? 32f : (absSpeed > 1.2f ? 22f : 14.5f);
        float rumbleAmp = isBoosting ? 0.022f : (absSpeed > 1.2f ? 0.014f : 0.009f);
        float bobY = MathF.Sin(_vehicleAnimClock * rumbleHz) * rumbleAmp;
        MeshNode.Position = new Vector3(0f, bobY, 0f);

        // 2. Suspension pitch (nose up on accel/boost, nose down on brake) + body roll into turns
        float targetPitch = Math.Clamp(accel * 0.009f + (isBoosting ? 0.055f : 0f) - (isBraking && absSpeed > 0.6f ? 0.052f : 0f), -0.085f, 0.085f);
        float targetRoll = Math.Clamp(-steerInput * MathF.Min(absSpeed * 0.014f, 0.095f), -0.10f, 0.10f);
        float smooth = 1.0f - MathF.Exp(-dt * 11.0f);
        _vehicleVisualPitch = Mathf.Lerp(_vehicleVisualPitch, targetPitch, smooth);
        _vehicleVisualRoll = Mathf.Lerp(_vehicleVisualRoll, targetRoll, smooth);

        Vector3 localRight = VehicleLocalForward.Cross(Vector3.Up).Normalized();
        Basis pitchBasis = new Basis(localRight, _vehicleVisualPitch);
        Basis rollBasis = new Basis(VehicleLocalForward, _vehicleVisualRoll);
        MeshNode.Basis = pitchBasis * rollBasis;

        // 3. Reactive brake lights + blinking Fuel Tanker roof hazard beacon
        if (_brakeLightMat != null)
        {
            bool brakeGlow = isBraking || (absSpeed < 0.35f && !isBoosting);
            _brakeLightMat.EmissionEnergyMultiplier = brakeGlow ? 4.8f : 1.35f;
        }
        if (_beaconLightMat != null)
        {
            float pulse = 0.5f + 0.5f * MathF.Sin(_vehicleAnimClock * 7.5f);
            _beaconLightMat.EmissionEnergyMultiplier = 0.6f + pulse * 4.4f;
        }

        // 4. Translucent pure-voxel exhaust puffs out the tailpipe!
        float exhaustRate = isBoosting ? 18.0f : (absSpeed > 1.2f ? 7.5f : 2.8f);
        _vehicleExhaustAccum += dt * exhaustRate;
        if (_vehicleExhaustAccum >= 1.0f)
        {
            _vehicleExhaustAccum = MathF.Min(_vehicleExhaustAccum - 1.0f, 1.0f);
            var pyro = (fireEngine as Elemental.ElementalFireEngine)?.VoxelPyro;
            if (pyro != null)
            {
                Vector3 tailWorld = GlobalTransform * VehicleTailpipeLocalOffset;
                Vector3 rearWorld = -(GlobalTransform.Basis * VehicleLocalForward).Normalized();
                float simTime = SandboxServices.Instance?.SimTime ?? 0f;
                pyro.SpawnExhaustPuff(tailWorld, rearWorld, simTime, isBoosting);
            }
        }
    }

    private Action<VoxelIslandBody, Vector3, float, Vector3>? _onHardImpact;
    private Vector3 _prevLinearVelocity;
    private Vector3 _prevAngularVelocity;
    private float _audioCooldown;
    private float _hardImpactCooldown;
    private float _edgeDigitizeCooldown;
    private int _edgeDigitizePulses;
    private bool _triggeredEdgeDigitize;
    private float _dissolveStartSimTime;
    private bool _isNuclearDecay;
    private float _nuclearDecayDurationSec = VoxelConstants.TinyRubbleDissolveDurationSec;
    private float _nuclearDustEmitAccum;
    private Vector3 _nuclearBlastOrigin;
    private float _settleSleepAccum;
    private float _settledFreezeAccum;
    private bool _appliedSettlingDamp;
    private bool _hasPendingHardImpact;
    private PendingImpact _pendingHardImpact;

    public bool IsSettledStaticFreeze { get; private set; }

    /// <summary>
    /// Wakes a settled static-frozen rubble chunk immediately when hit by a blast, anvil, car, or God Hand.
    /// </summary>
    public void WakeFromSettledFreeze()
    {
        if (!IsSettledStaticFreeze)
            return;
        IsSettledStaticFreeze = false;
        _settledFreezeAccum = 0f;
        _settleSleepAccum = 0f;
        Freeze = false;
        Sleeping = false;
    }

    /// <summary>
    /// Releases GPU mesh references immediately prior to QueueFree() so deleted chunks free VRAM right away.
    /// </summary>
    public void DisposeResourcesBeforeFree()
    {
        if (MeshNode != null && GodotObject.IsInstanceValid(MeshNode))
            MeshNode.Mesh = null;
        for (int i = 0; i < ColliderPool.Count; i++)
        {
            if (GodotObject.IsInstanceValid(ColliderPool[i]))
                ColliderPool[i].Shape = null;
        }
        ColliderPool.Clear();
    }

    /// <summary>
    /// Initializes this dynamic voxel island from a pure-C# <see cref="DetachedVoxelCluster"/>,
    /// building its greedy-meshed COM-centered visual <see cref="ArrayMesh"/> and pooled unscaled
    /// <see cref="BoxShape3D"/> Jolt colliders.
    /// </summary>
    public void Initialize(
        int bodyId,
        DetachedVoxelCluster cluster,
        float bornSimTime,
        Action<VoxelIslandBody, Vector3, float, Vector3>? onHardImpact,
        Basis? initialBasis = null,
        int splitGeneration = 0)
    {
        ArgumentNullException.ThrowIfNull(cluster);

        IslandBodyId = bodyId;
        BornSimTime = bornSimTime;
        SplitGeneration = Math.Max(0, splitGeneration);
        _onHardImpact = onHardImpact;

        Voxels = cluster.Voxels ?? Array.Empty<(VoxelCoord, VoxelCell)>();
        BoundsSize = new VoxelCoord(
            Math.Max(1, cluster.MaxCoord.X - cluster.MinCoord.X + 1),
            Math.Max(1, cluster.MaxCoord.Y - cluster.MinCoord.Y + 1),
            Math.Max(1, cluster.MaxCoord.Z - cluster.MinCoord.Z + 1));
        LocalComOffset = cluster.LocalComOffset;
        DominantMaterial = cluster.DominantMaterial;
        IsWholeBrickUnit = cluster.IsWholeBrickUnit;
        FromInternalFracture = cluster.FromInternalFracture;
        IsTinyLooseRubble = !IsDrivableVehicle && Voxels.Length <= VoxelConstants.TinyRubbleMaxVoxels;

        // Deterministic staggered fade delay (~2.0s..2.4s) for smallest rubble chips
        uint hash = (uint)(bodyId * 747796405 + 2891336453);
        hash = ((hash >> ((int)(hash >> 28) + 4)) ^ hash) * 277803737u;
        float delayT = ((hash ^ (hash >> 22)) & 0xFFFFu) / 65535.0f;
        DustFadeDelaySec = Mathf.Lerp(
            VoxelConstants.TinyRubbleDustDelayMinSec,
            VoxelConstants.TinyRubbleDustDelayMaxSec,
            delayT);

        float extX = BoundsSize.X * VoxelConstants.VoxelSize * 0.5f;
        float extY = BoundsSize.Y * VoxelConstants.VoxelSize * 0.5f;
        float extZ = BoundsSize.Z * VoxelConstants.VoxelSize * 0.5f;
        BoundingRadiusMeters = MathF.Max(0.08f, MathF.Sqrt(extX * extX + extY * extY + extZ * extZ));

        Name = $"VoxelIsland_{bodyId}";
        Mass = Mathf.Max(0.8f, cluster.TotalMassKg);
        // Disable expensive Jolt CCD on rubble chunks (vehicles enable CCD in ConfigureAsDrivableVehicle)
        ContinuousCd = IsDrivableVehicle;
        // Only monitor Jolt contacts on medium/large chunks capable of secondary fracture or vehicles
        ContactMonitor = (Voxels.Length >= 48 && SplitGeneration < MaxAllowedSplitGeneration) || IsDrivableVehicle;
        MaxContactsReported = 2;
        CanSleep = true;
        LinearDamp = 0.04f;
        AngularDamp = 0.08f;
        _appliedSettlingDamp = false;
        _settleSleepAccum = 0f;
        _settledFreezeAccum = 0f;
        IsSettledStaticFreeze = false;

        bool isGlass = DominantMaterial == VoxelMaterial.Glass;
        bool isWood = DominantMaterial is
            VoxelMaterial.WoodPlank or
            VoxelMaterial.WoodBeam or
            VoxelMaterial.CharredWood or
            VoxelMaterial.RoofShingle;

        // Share cached static PhysicsMaterial resources (zero per-chunk native Resource allocations!)
        PhysicsMaterialOverride = isGlass ? SharedGlassPhysMat : (isWood ? SharedWoodPhysMat : SharedMasonryPhysMat);

        bool isSmallRubble = !IsDrivableVehicle && Voxels.Length <= 28;
        ActiveCollisionLayer = isSmallRubble
            ? StructuralLayers.VoronoiShard
            : StructuralLayers.CompoundIsland;
        // Isolate small rubble pieces from O(N^2) pebble-on-pebble jitter storms while keeping full
        // solid collisions against ground, static buildings, big fallen slabs, props, and weapons!
        ActiveCollisionMask =
            StructuralLayers.Baseplate |
            StructuralLayers.StaticStructure |
            StructuralLayers.CompoundIsland |
            (isSmallRubble ? 0u : StructuralLayers.VoronoiShard) |
            StructuralLayers.InteractiveProp |
            StructuralLayers.ToolProjectile;

        CollisionLayer = ActiveCollisionLayer;
        CollisionMask = ActiveCollisionMask;

        // STRICT JOLT RULE: NEVER scale RigidBody3D or CollisionShape3D
        Scale = Vector3.One;

        // Dynamic collider LOD budget: cuts a 250-piece rubble pile from ~4,000 compound boxes down to ~300
        // while keeping crisp multi-box hulls on large slabs, beams, and drivable vehicles!
        int colliderBudget = Voxels.Length <= 28
            ? 1
            : (Voxels.Length <= 110 ? 2 : (Voxels.Length <= 320 ? 4 : 8));

        // Build greedy-meshed visual + LOD-budgeted BoxShape3D colliders centered on exact COM
        VoxelMeshData meshData = VoxelGreedyMesher.BuildLocalGridMesh(
            Voxels,
            BoundsSize,
            LocalComOffset,
            buildColliders: true,
            maxColliderBoxesOverride: colliderBudget);
        ArrayMesh? gdMesh = VoxelMeshBridge.BuildGodotMesh(meshData);

        // Only large slabs & vehicles cast multi-cascade directional shadows (eliminates 2x shadow draw calls on small rubble)
        var shadowMode = Voxels.Length >= 90 || IsDrivableVehicle
            ? GeometryInstance3D.ShadowCastingSetting.On
            : GeometryInstance3D.ShadowCastingSetting.Off;

        if (MeshNode == null || !GodotObject.IsInstanceValid(MeshNode))
        {
            MeshNode = new MeshInstance3D
            {
                Name = "VoxelIslandMesh",
                CastShadow = shadowMode
            };
            AddChild(MeshNode);
        }
        else
        {
            MeshNode.CastShadow = shadowMode;
        }
        MeshNode.Mesh = gdMesh;
        MeshNode.Position = Vector3.Zero;
        MeshNode.Rotation = Vector3.Zero;
        MeshNode.Scale = Vector3.One;

        VoxelColliderBox[] colliderBoxes = meshData.ColliderBoxes;
        if (colliderBoxes.Length > 0)
        {
            // Slightly inset dynamic island BoxShape3D extents (keeping Scale == Vector3.One):
            // - Pure glass shards inset 0.78x to glide cleanly past recessed 1-voxel glazing mullions.
            // - Solid fractured masonry/timber/concrete clusters get an 8mm per-face mortar-crack clearance
            //   so interlocking stair-step brick clusters burst cleanly out of walls instead of wedging at 0.000mm!
            colliderBoxes = new VoxelColliderBox[meshData.ColliderBoxes.Length];
            bool glassShard = isGlass && Voxels.Length <= 48;
            for (int i = 0; i < meshData.ColliderBoxes.Length; i++)
            {
                VoxelColliderBox b = meshData.ColliderBoxes[i];
                var sz = b.SizeMeters;
                if (glassShard)
                {
                    colliderBoxes[i] = new VoxelColliderBox(
                        b.CenterLocal,
                        new System.Numerics.Vector3(
                            MathF.Max(0.045f, sz.X * 0.78f),
                            MathF.Max(0.045f, sz.Y * 0.78f),
                            MathF.Max(0.045f, sz.Z * 0.78f)));
                }
                else
                {
                    const float mortarCrackShrink = 0.016f; // 8mm per face
                    colliderBoxes[i] = new VoxelColliderBox(
                        b.CenterLocal,
                        new System.Numerics.Vector3(
                            MathF.Max(0.06f, sz.X - mortarCrackShrink),
                            MathF.Max(0.06f, sz.Y - mortarCrackShrink),
                            MathF.Max(0.06f, sz.Z - mortarCrackShrink)));
                }
            }
        }

        VoxelMeshBridge.RebuildBoxColliders(this, colliderBoxes, ColliderPool);

        Vector3 worldPos = ToGd(cluster.WorldOrigin);
        LastKnownWorldPos = worldPos;
        Basis rotBasis = initialBasis?.Orthonormalized() ?? Basis.Identity;
        if (IsInsideTree())
        {
            GlobalTransform = new Transform3D(rotBasis, worldPos);
            ResetPhysicsInterpolation();
        }
        else
        {
            Transform = new Transform3D(rotBasis, worldPos);
        }

        Vector3 initLin = ClampMagnitude(ToGd(cluster.InitialLinearVelocity), MaxInitialLinearSpeedMps);
        Vector3 initAng = ClampMagnitude(ToGd(cluster.InitialAngularVelocity), MaxInitialAngularSpeedRad);
        LinearVelocity = initLin;
        AngularVelocity = initAng;
        _prevLinearVelocity = initLin;
        _prevAngularVelocity = initAng;

        ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(DominantMaterial);
        SetMeta("is_voxel_island", true);
        SetMeta("material_id", props.LegacyMaterialId);
        SetMeta("is_voronoi_shard", IsTinyLooseRubble);
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (!ContactMonitor || Sleeping || IsRetired || HiddenForRewind || IsVoidParked || Freeze || DissolvingToDust)
            return;

        if (SandboxServices.Instance?.TimeRewind is { IsRewinding: true })
            return;

        int contacts = state.GetContactCount();
        if (contacts > 0)
        {
            float maxSpeed = 0f;
            Vector3 bestContactWorld = state.Transform.Origin;
            Vector3 bestContactNormal = Vector3.Up;

            for (int c = 0; c < contacts; c++)
            {
                Vector3 contactWorld = state.GetContactColliderPosition(c);
                Vector3 contactLocal = state.GetContactLocalPosition(c);
                Vector3 contactNormal = state.GetContactLocalNormal(c);
                Vector3 contactImpulse = state.GetContactImpulse(c);

                Vector3 pointPreVel = _prevLinearVelocity + _prevAngularVelocity.Cross(contactLocal);
                float approachSpeed = Mathf.Max(0f, -pointPreVel.Dot(contactNormal));
                float impulseSpeed = contactImpulse.Length() / Mathf.Max(1.0f, Mass);
                float impactSpeed = Mathf.Max(approachSpeed, impulseSpeed * 1.1f);

                if (impactSpeed > maxSpeed)
                {
                    maxSpeed = impactSpeed;
                    bestContactWorld = contactWorld;
                    bestContactNormal = contactNormal.LengthSquared() > 1e-4f
                        ? contactNormal.Normalized()
                        : Vector3.Up;
                }
            }

            // Throttled material-authentic impact foley
            if (maxSpeed >= ImpactAudioMinSpeedMps && _audioCooldown <= 0f)
            {
                _audioCooldown = ImpactAudioCooldownSec;
                ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(DominantMaterial);
                float energy = 0.5f * Mathf.Clamp(Mass, 0.8f, 1200f) * maxSpeed * maxSpeed;
                bool isShatter = maxSpeed >= EffectiveHardImpactSpeedMps && Voxels.Length >= HardImpactMinVoxels;
                SandboxServices.Instance?.Audio?.PlayImpact(
                    new ImpactAudioEvent(props.AudioBankId, ToNum(bestContactWorld), energy, isShatter));
            }

            // High-impact secondary fracture queued cleanly for _PhysicsProcess (Jolt-safe!)
            if (maxSpeed >= EffectiveHardImpactSpeedMps &&
                CanSecondarySplit &&
                AgeSec >= HardImpactMinAgeSec &&
                _hardImpactCooldown <= 0f &&
                _onHardImpact != null &&
                !_hasPendingHardImpact)
            {
                _hardImpactCooldown = HardImpactCooldownSec;
                _hasPendingHardImpact = true;
                _pendingHardImpact = new PendingImpact(bestContactWorld, maxSpeed, bestContactNormal);
            }
        }

        _prevLinearVelocity = state.LinearVelocity;
        _prevAngularVelocity = state.AngularVelocity;
    }

    /// <summary>
    /// Advances live island simulation for one physics tick (called by <see cref="VoxelSandboxEngine"/>
    /// only when NOT rewinding). Returns <see langword="true"/> on the exact frame a chunk
    /// finishes fading out and is ready for immediate deletion.
    /// </summary>
    public bool TickLive(float dt, float simTime, float plateHalfExtent)
    {
        if (HiddenForRewind)
            return false;

        if (IsRetired)
        {
            if (RetiredByDissolve)
                AgeSinceDissolveSec += dt;
            return false;
        }

        if (IsVoidParked)
            return false;

        // Zero-interop fast path for settled static-frozen rubble chunks (0.000 ms Jolt & C# cost!)
        if (IsSettledStaticFreeze && !DissolvingToDust && !_isNuclearDecay && !_hasPendingHardImpact)
            return false;

        // Promote sleeping rubble (> 24 voxels) to static-kinematic freeze after 1.5s undisturbed sleep
        if (Sleeping && !IsDrivableVehicle && !IsTinyLooseRubble && !DissolvingToDust && !_isNuclearDecay && !_hasPendingHardImpact)
        {
            _settledFreezeAccum += dt;
            if (_settledFreezeAccum >= 1.5f)
            {
                FreezeMode = FreezeModeEnum.Kinematic;
                Freeze = true;
                ContactMonitor = false;
                IsSettledStaticFreeze = true;
            }
            return false;
        }
        _settledFreezeAccum = 0f;

        if (_audioCooldown > 0f) _audioCooldown = MathF.Max(0f, _audioCooldown - dt);
        if (_hardImpactCooldown > 0f) _hardImpactCooldown = MathF.Max(0f, _hardImpactCooldown - dt);
        if (_edgeDigitizeCooldown > 0f) _edgeDigitizeCooldown = MathF.Max(0f, _edgeDigitizeCooldown - dt);

        Vector3 pos = GlobalPosition;
        LastKnownWorldPos = pos;

        // Hologram frontier digitize burst when tumbling off the concrete arena slab
        if (pos.Y < 0.35f &&
            (MathF.Abs(pos.X) > plateHalfExtent - 0.35f || MathF.Abs(pos.Z) > plateHalfExtent - 0.35f))
        {
            bool shouldPulse = !_triggeredEdgeDigitize ||
                (_edgeDigitizePulses < 2 && _edgeDigitizeCooldown <= 0f && pos.Y < -1.2f);
            if (shouldPulse)
            {
                _triggeredEdgeDigitize = true;
                _edgeDigitizePulses++;
                _edgeDigitizeCooldown = 0.50f;
                float fxScale = Mathf.Clamp(BoundingRadiusMeters * 1.45f, 0.45f, 1.45f);
                SandboxServices.Instance?.TestbedPlate?.SpawnDigitizeEffect(pos, fxScale);
            }
        }

        // Fast deletion once fallen off the arena edge below Y = -18m
        if (pos.Y < VoidParkY)
        {
            IsVoidParked = true;
            _hasPendingHardImpact = false;
            return false;
        }

        AgeSec += dt;

        // Gentle settling damp after initial 1.0s tumble so stacked rubble piles stop micro-jittering cleanly
        if (!_appliedSettlingDamp && !IsDrivableVehicle && !Freeze && AgeSec >= 1.0f)
        {
            _appliedSettlingDamp = true;
            LinearDamp = 0.28f;
            AngularDamp = 0.46f;
        }

        // Fast settle-sleep: let large piles of resting debris drop to 0ms Jolt CPU quickly
        if (!IsDrivableVehicle && !Sleeping && !Freeze && AgeSec >= 0.40f)
        {
            if (LinearVelocity.LengthSquared() < 0.25f && AngularVelocity.LengthSquared() < 0.32f)
            {
                _settleSleepAccum += dt;
                if (_settleSleepAccum >= 0.22f)
                {
                    LinearVelocity = Vector3.Zero;
                    AngularVelocity = Vector3.Zero;
                    Sleeping = true;
                    _settleSleepAccum = 0f;
                    if (ContactMonitor && Voxels.Length < LargeSlabMinVoxels)
                        ContactMonitor = false;
                }
            }
            else
            {
                _settleSleepAccum = 0f;
            }
        }

        // Dispatch queued high-impact secondary fracture safely outside _IntegrateForces
        if (_hasPendingHardImpact)
        {
            _hasPendingHardImpact = false;
            PendingImpact hit = _pendingHardImpact;
            _onHardImpact?.Invoke(this, hit.ContactWorld, hit.SpeedMps, hit.ContactNormal);
            if (IsRetired)
                return false;
        }

        // Larger chunks stay solid unless explicitly dissolving (cap enforcement or nuclear decay)
        if (!IsTinyLooseRubble && !DissolvingToDust && !_isNuclearDecay)
            return false;

        if (!DissolvingToDust)
        {
            // Smallest rubble pieces (<= 24 voxels) smoothly fade out and delete after 2.0 seconds!
            if (AgeSec >= DustFadeDelaySec)
                BeginDustDissolve(simTime);
            return false;
        }

        // Progressive shrink & fade-out (works for 2s small rubble, cap-pruned rubble, and nuclear decay!)
        AgeSinceDissolveSec += dt;
        float dissolveDur = _isNuclearDecay ? _nuclearDecayDurationSec : VoxelConstants.TinyRubbleDissolveDurationSec;
        float t = Mathf.Clamp(AgeSinceDissolveSec / MathF.Max(0.25f, dissolveDur), 0f, 1f);

        if (_isNuclearDecay)
        {
            _nuclearDustEmitAccum += dt;
            if (_nuclearDustEmitAccum >= 0.15f && t < 0.96f)
            {
                _nuclearDustEmitAccum = 0f;
                var fx = SandboxServices.Instance?.ElementalFire;
                if (fx != null)
                {
                    NumVec3 tint = VoxelMaterialTable.GetDustTint(DominantMaterial);
                    Color dustCol = new(
                        Mathf.Lerp(tint.X, 0.34f, 0.50f),
                        Mathf.Lerp(tint.Y, 0.28f, 0.50f),
                        Mathf.Lerp(tint.Z, 0.25f, 0.50f),
                        1.0f);
                    Vector3 toOrigin = _nuclearBlastOrigin - GlobalPosition;
                    Vector3 driftDir = (new Vector3(toOrigin.X * 0.20f, 1.85f, toOrigin.Z * 0.20f) + LinearVelocity * 0.18f).Normalized();
                    fx.SpawnFractureDustParticles(
                        GlobalPosition,
                        driftDir,
                        dustCol,
                        count: 3,
                        spreadRadius: Mathf.Clamp(BoundingRadiusMeters * 0.85f, 0.18f, 0.65f),
                        speedScale: 0.95f);
                }
            }

            float shrinkT = Mathf.Clamp((t - 0.22f) / 0.78f, 0f, 1f);
            if (GodotObject.IsInstanceValid(MeshNode))
            {
                float visScale = MathF.Max(0.001f, 1.0f - shrinkT * shrinkT);
                MeshNode.Scale = Vector3.One * visScale;
            }
        }
        else if (GodotObject.IsInstanceValid(MeshNode))
        {
            float visScale = MathF.Max(0.001f, 1.0f - t * t);
            MeshNode.Scale = Vector3.One * visScale;
        }

        if (t >= 1.0f)
        {
            if (_isNuclearDecay)
            {
                FreezeMode = FreezeModeEnum.Kinematic;
                Freeze = true;
                LinearVelocity = Vector3.Zero;
                AngularVelocity = Vector3.Zero;
                CollisionLayer = 0;
                CollisionMask = 0;

                ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(DominantMaterial);
                SandboxServices.Instance?.ElementalFire?.InjectPulverizeDust(
                    GlobalPosition,
                    Mathf.Clamp(BoundingRadiusMeters * 2.1f, 0.45f, 1.25f),
                    props.LegacyMaterialId,
                    intensity: 0.45f);
            }
            RetiredByDissolve = true;
            RetiredAtSimTime = simTime;
            Visible = false;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Initiates smooth fade-out shrink into subtle material-tinted dust for small (&lt;= 24 voxel) rubble
    /// (or any rubble chunk when <paramref name="forceAnySize"/> is set for active-island budget cleanup).
    /// </summary>
    public void BeginDustDissolve(float simTime, bool forceAnySize = false)
    {
        if (DissolvingToDust || IsRetired || (!IsTinyLooseRubble && !forceAnySize))
            return;

        DissolvingToDust = true;
        IsSettledStaticFreeze = false;
        _isNuclearDecay = false;
        _dissolveStartSimTime = simTime;
        AgeSinceDissolveSec = 0f;
        _hasPendingHardImpact = false;

        FreezeMode = FreezeModeEnum.Kinematic;
        Freeze = true;
        LinearVelocity = Vector3.Zero;
        AngularVelocity = Vector3.Zero;
        CollisionLayer = 0;
        CollisionMask = 0;

        // Emit lightweight 2-mote fracture dust puff (never spams the 3D volumetric fluid grid per tiny chip!)
        NumVec3 tint = VoxelMaterialTable.GetDustTint(DominantMaterial);
        SandboxServices.Instance?.ElementalFire?.SpawnFractureDustParticles(
            LastKnownWorldPos,
            Vector3.Up,
            new Color(tint.X, tint.Y, tint.Z, 1.0f),
            count: 2,
            spreadRadius: Mathf.Clamp(BoundingRadiusMeters * 0.75f, 0.12f, 0.40f),
            speedScale: 0.65f);
    }

    /// <summary>
    /// Flags ANY voxel island caught inside a nuclear detonation's thermal decay zone to tumble
    /// outward while progressively crumbling &amp; fading away into glowing ash and drifting dust
    /// over <paramref name="durationSec"/> seconds (100% lossless Time Rewind compatible).
    /// </summary>
    public void BeginNuclearDecayToDust(float simTime, Vector3 blastOrigin, float durationSec = 1.65f)
    {
        if (IsRetired || HiddenForRewind)
            return;
        if (DissolvingToDust && _isNuclearDecay)
            return;

        DissolvingToDust = true;
        _isNuclearDecay = true;
        _nuclearBlastOrigin = blastOrigin;
        _nuclearDecayDurationSec = MathF.Max(0.45f, durationSec);
        _dissolveStartSimTime = simTime;
        AgeSinceDissolveSec = 0f;
        _nuclearDustEmitAccum = 0.08f; // Emit initial ash burst quickly
        _hasPendingHardImpact = false;
    }

    /// <summary>
    /// Retires this parent island cleanly after secondary fracture split, keeping it hidden
    /// for 16s so Hold-Ctrl+Z Time Rewind seamlessly reassembles it.
    /// </summary>
    public void MarkRetiredBySplit(float simTime)
    {
        if (IsRetired)
            return;

        RetiredBySplit = true;
        RetiredAtSimTime = simTime;
        DissolvingToDust = false;
        _isNuclearDecay = false;
        _hasPendingHardImpact = false;

        FreezeMode = FreezeModeEnum.Kinematic;
        Freeze = true;
        LinearVelocity = Vector3.Zero;
        AngularVelocity = Vector3.Zero;
        CollisionLayer = 0;
        CollisionMask = 0;
        Visible = false;
    }

    /// <summary>
    /// Hides or reveals this island during active Time Rewind playback when crossing <see cref="BornSimTime"/>.
    /// </summary>
    public void SetHiddenForRewind(bool hidden)
    {
        HiddenForRewind = hidden;
        _hasPendingHardImpact = false;

        if (hidden)
        {
            FreezeMode = FreezeModeEnum.Kinematic;
            Freeze = true;
            CollisionLayer = 0;
            CollisionMask = 0;
            Visible = false;
        }
        else if (!IsRetired && !IsVoidParked)
        {
            Visible = true;
            if (GodotObject.IsInstanceValid(MeshNode))
                MeshNode.Scale = Vector3.One;
        }
    }

    /// <summary>
    /// Restores a split or dust-dissolved island when Time Rewind scrubs back before <see cref="RetiredAtSimTime"/>.
    /// </summary>
    public void RestoreFromRetirementForRewind(float currentSimTime)
    {
        bool wasDissolved = RetiredByDissolve;
        RetiredBySplit = false;
        RetiredByDissolve = false;
        RetiredAtSimTime = 0f;
        HiddenForRewind = false;
        _hasPendingHardImpact = false;

        if (wasDissolved && currentSimTime >= _dissolveStartSimTime)
        {
            DissolvingToDust = true;
            SyncDissolveVisualDuringRewind(currentSimTime);
        }
        else
        {
            DissolvingToDust = false;
            _isNuclearDecay = false;
            AgeSinceDissolveSec = 0f;
            RestAgeSec = 0f;
            if (GodotObject.IsInstanceValid(MeshNode))
                MeshNode.Scale = Vector3.One;
        }

        if (!IsVoidParked)
            Visible = true;
    }

    /// <summary>
    /// Smoothly reverses the dust-shrink animation during active Time Rewind playback.
    /// </summary>
    public void SyncDissolveVisualDuringRewind(float currentSimTime)
    {
        if (!DissolvingToDust)
            return;

        if (currentSimTime <= _dissolveStartSimTime)
        {
            DissolvingToDust = false;
            _isNuclearDecay = false;
            AgeSinceDissolveSec = 0f;
            RestAgeSec = MathF.Max(0f, DustFadeDelaySec - 1.0f);
            if (GodotObject.IsInstanceValid(MeshNode))
                MeshNode.Scale = Vector3.One;
            return;
        }

        float elapsed = currentSimTime - _dissolveStartSimTime;
        AgeSinceDissolveSec = MathF.Max(0f, elapsed);
        float dur = _isNuclearDecay ? _nuclearDecayDurationSec : VoxelConstants.TinyRubbleDissolveDurationSec;
        float t = Mathf.Clamp(elapsed / MathF.Max(0.25f, dur), 0f, 1f);
        float shrinkT = _isNuclearDecay ? Mathf.Clamp((t - 0.22f) / 0.78f, 0f, 1f) : t;
        if (GodotObject.IsInstanceValid(MeshNode))
            MeshNode.Scale = Vector3.One * MathF.Max(0.001f, 1.0f - shrinkT * shrinkT);
    }

    /// <summary>
    /// Finalizes physics layers &amp; freeze state when Time Rewind commits back into live play.
    /// </summary>
    public void CommitLiveStateAfterRewind()
    {
        _hasPendingHardImpact = false;

        if (IsVoidParked && GlobalPosition.Y >= VoidUnparkY)
        {
            IsVoidParked = false;
            _triggeredEdgeDigitize = false;
            _edgeDigitizePulses = 0;
        }

        if (IsRetired || HiddenForRewind || IsVoidParked)
            return;

        if (DissolvingToDust && !_isNuclearDecay)
        {
            FreezeMode = FreezeModeEnum.Kinematic;
            Freeze = true;
            CollisionLayer = 0;
            CollisionMask = 0;
            Visible = true;
            return;
        }

        if (GodotObject.IsInstanceValid(MeshNode))
            MeshNode.Scale = Vector3.One;

        CollisionLayer = ActiveCollisionLayer;
        CollisionMask = ActiveCollisionMask;
        Scale = Vector3.One;
        Freeze = false;
        Visible = true;
        LastKnownWorldPos = GlobalPosition;
        _prevLinearVelocity = LinearVelocity;
        _prevAngularVelocity = AngularVelocity;
    }

    private static Vector3 ToGd(NumVec3 v) => new(v.X, v.Y, v.Z);
    private static NumVec3 ToNum(Vector3 v) => new(v.X, v.Y, v.Z);

    private static Vector3 ClampMagnitude(Vector3 v, float maxLen)
    {
        float lenSq = v.LengthSquared();
        if (lenSq <= maxLen * maxLen)
            return v;
        return v * (maxLen / MathF.Sqrt(lenSq));
    }
}
