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
    public const float VoidParkY = -40.0f;
    public const float VoidUnparkY = -38.0f;
    public const float RewindGraceRetentionSec = 16.0f;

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

    public int MaxAllowedSplitGeneration => Voxels.Length >= LargeSlabMinVoxels ? 2 : 1;
    public float EffectiveHardImpactSpeedMps =>
        IsPlayerDriving
            ? 24.0f
            : (IsDrivableVehicle
                ? 15.5f
                : (Voxels.Length >= LargeSlabMinVoxels ? LargeSlabHardImpactSpeedMps : HardImpactMinSpeedMps));
    public bool CanSecondarySplit =>
        !IsRetired &&
        !DissolvingToDust &&
        !HiddenForRewind &&
        !IsVoidParked &&
        !IsPlayerDriving &&
        Voxels.Length >= HardImpactMinVoxels &&
        SplitGeneration < MaxAllowedSplitGeneration;

    public void ConfigureAsDrivableVehicle(VoxelVehicleKind kind, Vector3 localForward)
    {
        IsDrivableVehicle = true;
        VehicleKind = kind;
        Vector3 f = new(localForward.X, 0f, localForward.Z);
        VehicleLocalForward = f.LengthSquared() > 1e-6f ? f.Normalized() : Vector3.Right;
        ContinuousCd = true;
        LinearDamp = 0.08f;
        AngularDamp = 3.6f;
        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = 0.06f,
            Bounce = 0.02f
        };
    }

    public Vector3 GetWorldForwardFlat()
    {
        Vector3 wf = GlobalTransform.Basis * VehicleLocalForward;
        wf.Y = 0f;
        return wf.LengthSquared() > 1e-6f ? wf.Normalized() : Vector3.Right;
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
    private bool _hasPendingHardImpact;
    private PendingImpact _pendingHardImpact;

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
        IsTinyLooseRubble = Voxels.Length <= VoxelConstants.TinyRubbleMaxVoxels;

        // Deterministic per-island weathering delay in [25.0s .. 32.0s] for tiny <= 6-voxel chips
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
        ContinuousCd = Voxels.Length <= 48;
        ContactMonitor = true;
        MaxContactsReported = 6;
        CanSleep = true;
        LinearDamp = 0.04f;
        AngularDamp = 0.08f;

        bool isGlass = DominantMaterial == VoxelMaterial.Glass;
        bool isWood = DominantMaterial is
            VoxelMaterial.WoodPlank or
            VoxelMaterial.WoodBeam or
            VoxelMaterial.CharredWood or
            VoxelMaterial.RoofShingle;

        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = isGlass ? 0.16f : 0.68f,
            Bounce = isGlass ? 0.28f : (isWood ? 0.12f : 0.05f)
        };

        ActiveCollisionLayer = Voxels.Length <= 12
            ? StructuralLayers.VoronoiShard
            : StructuralLayers.CompoundIsland;
        ActiveCollisionMask =
            StructuralLayers.Baseplate |
            StructuralLayers.StaticStructure |
            StructuralLayers.CompoundIsland |
            StructuralLayers.VoronoiShard |
            StructuralLayers.InteractiveProp |
            StructuralLayers.ToolProjectile;

        CollisionLayer = ActiveCollisionLayer;
        CollisionMask = ActiveCollisionMask;

        // STRICT JOLT RULE: NEVER scale RigidBody3D or CollisionShape3D
        Scale = Vector3.One;

        // Build greedy-meshed visual + merged <= 24 BoxShape3D colliders centered on exact COM
        VoxelMeshData meshData = VoxelGreedyMesher.BuildLocalGridMesh(
            Voxels,
            BoundsSize,
            LocalComOffset,
            buildColliders: true);
        ArrayMesh? gdMesh = VoxelMeshBridge.BuildGodotMesh(meshData);

        var shadowMode = Voxels.Length >= 6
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
        if (IsRetired || HiddenForRewind || IsVoidParked || Freeze || DissolvingToDust)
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
    /// only when NOT rewinding). Returns <see langword="true"/> on the exact frame a tiny loose chip
    /// finishes weathering into dust.
    /// </summary>
    public bool TickLive(float dt, float simTime, float plateHalfExtent)
    {
        if (_audioCooldown > 0f) _audioCooldown = MathF.Max(0f, _audioCooldown - dt);
        if (_hardImpactCooldown > 0f) _hardImpactCooldown = MathF.Max(0f, _hardImpactCooldown - dt);
        if (_edgeDigitizeCooldown > 0f) _edgeDigitizeCooldown = MathF.Max(0f, _edgeDigitizeCooldown - dt);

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

        Vector3 pos = GlobalPosition;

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

        // Void-fall parking below Y = -40m for lossless 15s Time Rewind
        if (pos.Y < VoidParkY)
        {
            IsVoidParked = true;
            _hasPendingHardImpact = false;
            SandboxServices.Instance?.TimeRewind?.ParkVoidBody(IslandBodyId, this);
            return false;
        }

        AgeSec += dt;

        // Dispatch queued high-impact secondary fracture safely outside _IntegrateForces
        if (_hasPendingHardImpact)
        {
            _hasPendingHardImpact = false;
            PendingImpact hit = _pendingHardImpact;
            _onHardImpact?.Invoke(this, hit.ContactWorld, hit.SpeedMps, hit.ContactNormal);
            if (IsRetired)
                return false;
        }

        // ZERO-DISAPPEAR SOLID PERSISTENCE POLICY:
        // Islands > 6 voxels stay PERMANENTLY SOLID forever unless explicitly decayed by a nuclear detonation!
        if (!IsTinyLooseRubble && !_isNuclearDecay)
            return false;

        if (!DissolvingToDust)
        {
            bool atRest = Sleeping ||
                (LinearVelocity.LengthSquared() < 0.06f && AngularVelocity.LengthSquared() < 0.12f);
            if (atRest)
            {
                RestAgeSec += dt;
                if (RestAgeSec >= DustFadeDelaySec)
                    BeginDustDissolve(simTime);
            }
            else
            {
                // Disturbed by another falling brick/blast: reset rest timer cleanly!
                RestAgeSec = 0f;
            }
            return false;
        }

        // Progressive shrink & dust-fade (works for both resting tiny chips AND tumbling nuclear decay chunks!)
        AgeSinceDissolveSec += dt;
        float dissolveDur = _isNuclearDecay ? _nuclearDecayDurationSec : VoxelConstants.TinyRubbleDissolveDurationSec;
        float t = Mathf.Clamp(AgeSinceDissolveSec / MathF.Max(0.25f, dissolveDur), 0f, 1f);

        if (_isNuclearDecay)
        {
            // Shed streams of warm ash & material-tinted dust while tumbling outward & decaying away!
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

            // Smooth fade-shrink on child MeshNode starting at t=0.22 (strictly obeys Jolt Golden Rule!)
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
    /// Initiates gentle weathering dissolve into material-tinted dust for tiny (&lt;= 6 voxel) chips.
    /// Obeys the strict Jolt Golden Rule: freeze + disable collision first, scale ONLY child MeshNode.
    /// </summary>
    public void BeginDustDissolve(float simTime)
    {
        if (DissolvingToDust || IsRetired || !IsTinyLooseRubble)
            return;

        DissolvingToDust = true;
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

        ref readonly VoxelMaterialProps props = ref VoxelMaterialTable.Get(DominantMaterial);
        float dustRadius = Mathf.Clamp(BoundingRadiusMeters * 1.9f, 0.35f, 0.85f);
        SandboxServices.Instance?.ElementalFire?.InjectPulverizeDust(
            GlobalPosition,
            dustRadius,
            props.LegacyMaterialId,
            intensity: 0.36f);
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
