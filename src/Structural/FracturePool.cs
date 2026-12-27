using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Structural;

/// <summary>
/// Pre-warmed Voronoi shard RigidBody3D pool and persistent static rubble manager.
/// Enforces QualityPreset.MaxActiveShards (200/350/500/800) and MaxStaticRubble (400/700/1000/1500),
/// accelerated shrink-cull under the 33ms Emergency Frame Governor, strict Golden Rule shrink-cull
/// (disable collision + freeze first, scale ONLY child MeshInstance3D), void-fall parking below Y = -40m
/// for 15s Hold-Ctrl+Z rewind, and throttled impact audio.
/// </summary>
public partial class FracturePool : Node3D
{
    public const float VoidParkY = -40.0f;
    public const float VoidUnparkY = -38.0f;
    private const int PrewarmShardCount = 160;
    private const float ImpactVelocityThreshold = 2.8f;
    private const float ShardAudioCooldownSec = 0.16f;
    private const float TinyShardRadiusThreshold = 0.42f;

    private enum ShardState
    {
        Pooled = 0,
        Active = 1,
        Shrinking = 2,
        VoidParked = 3
    }

    private sealed class ShardSlot
    {
        public RigidBody3D Body = null!;
        public MeshInstance3D MeshNode = null!;
        public CollisionShape3D ShapeNode = null!;

        public ShardState State;
        public int RewindBodyId;
        public bool RegisteredWithRewind;
        public string MaterialId = "concrete";
        public string AudioBankId = "concrete";
        public bool IsGlassPane;
        public SurfaceSlotRole[] SurfaceRoles = [SurfaceSlotRole.OuterFacade];
        public Color DustTint = new(0.76f, 0.75f, 0.72f, 1.0f);
        public float DustIntensityScale = 1.0f;
        public float RelativeMass = 0.5f;
        public float BoundingRadius = 0.25f;
        public Vector3 LocalOffset;
        public float CharAmount;
        public float SootAmount;
        public float Wetness;

        public float AgeSec;
        public float SettleTimer;
        public float ShrinkTimer;
        public float ShrinkDuration = 0.35f;
        public float AudioCooldown;
        public bool TriggeredEdgeDigitize;
        public float EdgeDigitizeCooldown;
        public int EdgeDigitizePulses;
        public Vector3 PrevVelocity;
    }

    private sealed class RubbleSlot
    {
        public MeshInstance3D MeshNode = null!;
        public string MaterialId = "concrete";
        public bool IsGlassPane;
        public SurfaceSlotRole[] SurfaceRoles = [SurfaceSlotRole.OuterFacade];
        public float BoundingRadius;
        public float AgeSinceConvertSec;
        public bool HiddenForRewind;
        public bool Shrinking;
        public float ShrinkTimer;
        public float ShrinkDuration = 0.35f;
    }

    private StructuralMeshFactory _meshFactory = null!;
    private Node3D _activeRoot = null!;
    private Node3D _rubbleRoot = null!;

    private readonly Stack<ShardSlot> _freePool = new(256);
    private readonly List<ShardSlot> _activeShards = new(512);
    private readonly List<ShardSlot> _shrinkingShards = new(128);
    private readonly List<ShardSlot> _voidParkedShards = new(128);
    private readonly List<RubbleSlot> _staticRubble = new(1024);

    private int _maxActiveShards = 500;
    private int _maxStaticRubble = 1000;
    private bool _governorThrottled;
    private int _variantCounter;
    private int _nextShardBodyId = 200_000;
    private float _prevRewindBufferedSec;
    private readonly Random _rng = new(1337);

    public int ActiveShardCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _activeShards.Count; i++)
            {
                var b = _activeShards[i].Body;
                if (GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && b.Visible)
                    count++;
            }
            return count;
        }
    }

    public int StaticRubbleCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _staticRubble.Count; i++)
            {
                var rub = _staticRubble[i];
                if (!rub.HiddenForRewind && GodotObject.IsInstanceValid(rub.MeshNode) && rub.MeshNode.Visible)
                    count++;
            }
            return count;
        }
    }

    public int MaxActiveShards => _maxActiveShards;
    public int MaxStaticRubble => _maxStaticRubble;

    public void Initialize(StructuralMeshFactory meshFactory)
    {
        _meshFactory = meshFactory;
    }

    public override void _Ready()
    {
        _meshFactory ??= new StructuralMeshFactory();

        _activeRoot = new Node3D { Name = "ActiveVoronoiShards" };
        _rubbleRoot = new Node3D { Name = "PersistentStaticRubble" };
        AddChild(_activeRoot);
        AddChild(_rubbleRoot);

        PrewarmPool(PrewarmShardCount);
    }

    public void ApplyQualityPreset(QualityPreset preset, bool governorThrottled)
    {
        _maxActiveShards = Math.Max(40, preset.MaxActiveShards);
        _maxStaticRubble = Math.Max(80, preset.MaxStaticRubble);
        _governorThrottled = governorThrottled;

        EnforceActiveBudget(0);
        EnforceRubbleBudget();
    }

    /// <summary>
    /// Spawns Voronoi fracture chunks for a shattered architectural piece.
    /// </summary>
    public void SpawnPieceFracture(
        PieceSpec piece,
        MaterialSpec mat,
        Transform3D pieceWorldXform,
        Vector3 baseLinearVel,
        Vector3 baseAngularVel,
        Vector3 breakImpulse,
        float charAmount,
        float sootAmount,
        float wetness,
        List<int>? outSpawnedBodyIds = null)
    {
        var chunks = _meshFactory.GetFractureTemplates(piece, mat, _variantCounter++);
        if (chunks.Length == 0) return;

        float pieceTotalMassKg = Mathf.Max(8f, mat.MassMultiplier * piece.MassScale * 120f);
        float pieceRelMass = Mathf.Max(0.15f, mat.MassMultiplier * piece.MassScale);

        SpawnChunksInternal(
            chunks,
            mat,
            isGlassPane: false,
            pieceWorldXform,
            pieceTotalMassKg,
            pieceRelMass,
            baseLinearVel,
            baseAngularVel,
            breakImpulse,
            charAmount,
            sootAmount,
            wetness,
            outSpawnedBodyIds
        );
    }

    /// <summary>
    /// Spawns sparkling triangular glass daggers from a shattered window_wall, curtain_wall, or door_wall transom pane.
    /// </summary>
    public void SpawnGlassPaneFracture(
        MaterialSpec glassMat,
        Transform3D pieceWorldXform,
        Vector3 impactImpulse,
        List<int>? outSpawnedBodyIds = null,
        Aabb? glassBounds = null)
    {
        var chunks = _meshFactory.GetGlassPaneFractureTemplates(_variantCounter++);
        if (chunks.Length == 0) return;

        SpawnChunksInternal(
            chunks,
            glassMat,
            isGlassPane: true,
            pieceWorldXform,
            pieceTotalMassKg: 28f,
            pieceRelMass: 0.35f,
            baseLinearVel: Vector3.Zero,
            baseAngularVel: Vector3.Zero,
            breakImpulse: impactImpulse,
            charAmount: 0f,
            sootAmount: 0f,
            wetness: 0f,
            outSpawnedBodyIds,
            glassBounds
        );
    }

    private void SpawnChunksInternal(
        FractureChunkTemplate[] chunks,
        MaterialSpec mat,
        bool isGlassPane,
        Transform3D pieceWorldXform,
        float pieceTotalMassKg,
        float pieceRelMass,
        Vector3 baseLinearVel,
        Vector3 baseAngularVel,
        Vector3 breakImpulse,
        float charAmount,
        float sootAmount,
        float wetness,
        List<int>? outSpawnedBodyIds,
        Aabb? glassBounds = null)
    {
        // Under heavy governor throttling, spawn slightly fewer tiny chunks per shatter to preserve 30+ FPS
        int step = _governorThrottled && chunks.Length > 6 ? 2 : 1;
        int spawnCount = (chunks.Length + step - 1) / step;
        EnforceActiveBudget(spawnCount);

        Vector3 pieceCenterLocal = glassBounds.HasValue ? glassBounds.Value.GetCenter() : new Vector3(0f, 1.0f, 0f);
        Vector3 pieceCenterWorld = pieceWorldXform * pieceCenterLocal;
        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        bool rewinding = rewind is { IsRewinding: true };
        Color dustTint = StructuralMeshFactory.GetMaterialDustTint(mat);
        float dustScale = StructuralMeshFactory.GetMaterialDustIntensityScale(mat);

        // If glassBounds differs from the default 1.16x1.16m window_wall pane (e.g. giant curtain_wall or
        // upper door_wall transom), remap shard local offsets smoothly to fill the exact glazing footprint!
        Vector3 glassOffsetDelta = Vector3.Zero;
        Vector3 glassSpanScale = Vector3.One;
        if (isGlassPane && glassBounds.HasValue)
        {
            var gb = glassBounds.Value;
            glassOffsetDelta = gb.GetCenter() - new Vector3(0f, 1.0f, 0f);
            glassSpanScale = new Vector3(
                Mathf.Clamp(gb.Size.X / 1.16f, 0.35f, 1.75f),
                Mathf.Clamp(gb.Size.Y / 1.16f, 0.22f, 1.55f),
                1.0f
            );
        }

        for (int i = 0; i < chunks.Length; i += step)
        {
            var tmpl = chunks[i];
            ShardSlot slot = AcquireShardSlot();
            if (slot == null) break;

            Vector3 localPos = tmpl.LocalOffset;
            if (isGlassPane && glassBounds.HasValue)
            {
                Vector3 rel = localPos - new Vector3(0f, 1.0f, 0f);
                localPos = new Vector3(rel.X * glassSpanScale.X, rel.Y * glassSpanScale.Y, rel.Z)
                    + new Vector3(0f, 1.0f, 0f) + glassOffsetDelta;
            }

            Vector3 worldPos = pieceWorldXform * localPos;
            Basis worldBasis = pieceWorldXform.Basis.Orthonormalized();

            slot.State = ShardState.Active;
            slot.RewindBodyId = _nextShardBodyId++;
            slot.MaterialId = mat.Id;
            slot.AudioBankId = isGlassPane ? "glass" : mat.AudioBankId;
            slot.IsGlassPane = isGlassPane;
            slot.SurfaceRoles = tmpl.SurfaceRoles;
            slot.DustTint = dustTint;
            slot.DustIntensityScale = dustScale;
            slot.RelativeMass = Mathf.Max(0.05f, pieceRelMass * tmpl.MassFraction);
            slot.BoundingRadius = tmpl.BoundingRadius;
            slot.LocalOffset = tmpl.LocalOffset;
            slot.CharAmount = charAmount;
            slot.SootAmount = sootAmount;
            slot.Wetness = wetness;
            slot.AgeSec = 0f;
            slot.SettleTimer = 0f;
            slot.ShrinkTimer = 0f;
            slot.AudioCooldown = 0.08f; // Brief grace so spawn contact doesn't immediately double-play shatter sound
            slot.TriggeredEdgeDigitize = false;
            slot.EdgeDigitizeCooldown = 0f;
            slot.EdgeDigitizePulses = 0;

            // Configure multi-surface geometry & shape cleanly (Body & Shape scale always remain 1.0!)
            slot.MeshNode.Mesh = tmpl.ChunkMesh;
            StructuralMeshFactory.ApplySurfaceMaterials(slot.MeshNode, tmpl.SurfaceRoles, mat, isGlassPane);
            slot.MeshNode.Scale = Vector3.One;
            StructuralMeshFactory.ApplyInstanceThermalStress(
                slot.MeshNode,
                charAmount,
                sootAmount,
                wetness,
                stressRatio: 0f,
                localTriplanar: true,
                damageRatio: isGlassPane ? 0.55f : 0.35f,
                localTriplanarOffset: tmpl.LocalOffset
            );

            slot.ShapeNode.Shape = tmpl.ChunkShape;
            slot.ShapeNode.Scale = Vector3.One;

            // Material-authentic physics damping & rotational characteristics
            FractureArchetype style = isGlassPane ? FractureArchetype.GlassShatter : mat.FractureStyle;
            float linDamp, angDamp, scatterBase, scatterJitter, spinRange, breakScale;
            switch (style)
            {
                case FractureArchetype.Masonry: // Brick: crisp masonry tumble; loose small bricks pop slightly brisker
                {
                    bool isLooseBrick = tmpl.BoundingRadius < 0.24f;
                    linDamp = 0.09f;
                    angDamp = 0.16f;
                    scatterBase = isLooseBrick ? 1.55f : 1.05f;
                    scatterJitter = isLooseBrick ? 1.50f : 1.15f;
                    spinRange = isLooseBrick ? 9.5f : 5.8f;
                    breakScale = isLooseBrick ? 1.18f : 0.94f;
                    break;
                }
                case FractureArchetype.Splinter: // Wood: lightweight high-spin fibrous splinters flying along grain
                {
                    linDamp = 0.11f;
                    angDamp = 0.12f;
                    scatterBase = 1.65f;
                    scatterJitter = 1.85f;
                    spinRange = 12.5f;
                    breakScale = 1.15f;
                    break;
                }
                case FractureArchetype.MetalBend: // Steel: heavy sheared/bent plates with high rotational inertia
                {
                    linDamp = 0.05f;
                    angDamp = 0.24f;
                    scatterBase = 0.78f;
                    scatterJitter = 0.95f;
                    spinRange = 3.6f;
                    breakScale = 0.85f;
                    break;
                }
                case FractureArchetype.GlassShatter: // Glass: high-velocity glittering radial dagger burst
                {
                    linDamp = 0.06f;
                    angDamp = 0.08f;
                    scatterBase = 2.85f;
                    scatterJitter = 2.55f;
                    spinRange = 15.5f;
                    breakScale = 1.28f;
                    break;
                }
                case FractureArchetype.Slab: // Concrete: heavy angular rebar-slab chunks with grounded momentum
                default:
                {
                    linDamp = 0.06f;
                    angDamp = 0.20f;
                    scatterBase = 0.92f;
                    scatterJitter = 1.15f;
                    spinRange = 4.6f;
                    breakScale = 0.92f;
                    break;
                }
            }

            slot.Body.Mass = Mathf.Max(1.5f, pieceTotalMassKg * tmpl.MassFraction);
            slot.Body.LinearDamp = linDamp;
            slot.Body.AngularDamp = angDamp;
            slot.Body.GlobalTransform = new Transform3D(worldBasis, worldPos);
            slot.Body.Scale = Vector3.One;
            slot.Body.ResetPhysicsInterpolation();
            slot.Body.CollisionLayer = StructuralLayers.VoronoiShard;
            slot.Body.CollisionMask = StructuralLayers.ShardMask;
            slot.Body.Freeze = false;
            slot.Body.Sleeping = false;
            slot.Body.Visible = true;
            slot.Body.SetMeta("material_id", mat.Id);
            slot.Body.SetMeta("is_voronoi_shard", true);

            // Compute physically authentic shard velocity: base body velocity + angular lever arm + material break scatter
            Vector3 radialOut = worldPos - pieceCenterWorld;
            if (radialOut.LengthSquared() < 0.001f)
            {
                radialOut = new Vector3((float)_rng.NextDouble() - 0.5f, 0.35f, (float)_rng.NextDouble() - 0.5f);
            }
            radialOut = radialOut.Normalized();

            // Wood splinters favor lateral grain trajectory slightly along piece local X
            if (style == FractureArchetype.Splinter)
            {
                Vector3 grainAxis = worldBasis.X * (((float)_rng.NextDouble() - 0.5f) * 0.75f);
                radialOut = (radialOut + grainAxis).Normalized();
            }

            float scatterMag = scatterBase + (float)_rng.NextDouble() * scatterJitter;
            Vector3 rotVel = baseAngularVel.Cross(worldPos - pieceWorldXform.Origin);
            Vector3 finalVel = baseLinearVel + rotVel + breakImpulse * breakScale + radialOut * scatterMag;
            if (finalVel.Length() > 55f)
            {
                finalVel = finalVel.Normalized() * 55f;
            }

            Vector3 angSpin = baseAngularVel + new Vector3(
                ((float)_rng.NextDouble() - 0.5f) * spinRange,
                ((float)_rng.NextDouble() - 0.5f) * spinRange,
                ((float)_rng.NextDouble() - 0.5f) * spinRange
            );

            slot.Body.LinearVelocity = finalVel;
            slot.Body.AngularVelocity = angSpin;
            slot.PrevVelocity = finalVel;

            if (rewind != null && !rewinding)
            {
                rewind.RegisterTrackedBody(slot.RewindBodyId, slot.Body, isGlassPane ? "glass_shard" : "shard");
                slot.RegisteredWithRewind = true;
            }
            else
            {
                slot.RegisteredWithRewind = false;
            }

            outSpawnedBodyIds?.Add(slot.RewindBodyId);
            _activeShards.Add(slot);
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        if (dt <= 0f) return;

        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        bool isRewinding = rewind is { IsRewinding: true };
        float curBuffered = rewind?.BufferedSeconds ?? 0f;
        float rewindDelta = isRewinding
            ? Mathf.Max(0f, _prevRewindBufferedSec - curBuffered)
            : 0f;
        _prevRewindBufferedSec = curBuffered;

        UpdateActiveShards(dt, isRewinding);
        UpdateVoidParkedShards(isRewinding);
        UpdateShrinkingShards(dt);
        UpdateStaticRubble(dt, isRewinding, rewindDelta);
    }

    /// <summary>
    /// Called by StructuralEngine when Hold-Ctrl+Z releases so unborn shards/rubble are pruned immediately
    /// and surviving active shards resume Jolt physics with clean velocity/audio state.
    /// </summary>
    public void OnRewindCommitted()
    {
        for (int i = _activeShards.Count - 1; i >= 0; i--)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            {
                _activeShards.RemoveAt(i);
                continue;
            }

            if (!slot.Body.Visible)
            {
                _activeShards.RemoveAt(i);
                ReturnSlotToPool(slot);
                continue;
            }

            slot.PrevVelocity = slot.Body.LinearVelocity;
            slot.AudioCooldown = 0.14f;
            slot.SettleTimer = 0f;
        }

        for (int i = _staticRubble.Count - 1; i >= 0; i--)
        {
            var rub = _staticRubble[i];
            if (!GodotObject.IsInstanceValid(rub.MeshNode))
            {
                _staticRubble.RemoveAt(i);
                continue;
            }

            if (rub.HiddenForRewind || rub.AgeSinceConvertSec < 0f)
            {
                rub.MeshNode.QueueFree();
                _staticRubble.RemoveAt(i);
            }
        }
    }

    private void UpdateActiveShards(float dt, bool isRewinding)
    {
        bool nearBudget = _activeShards.Count >= (int)(_maxActiveShards * 0.85f);
        float settleRequiredSec = (_governorThrottled && nearBudget) ? 0.75f : 1.85f;
        float minAgeBeforeRubble = nearBudget ? 1.2f : 4.5f;
        IAudioEngine? audio = SandboxServices.Instance?.Audio;
        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        IElementalFireEngine? fire = SandboxServices.Instance?.ElementalFire;
        ITestbedPlate? plate = SandboxServices.Instance?.TestbedPlate;
        float halfCore = StructuralMeshFactory.GetSolidCoreHalfExtent();
        int dustBudgetThisTick = 3;
        int digitizeBudgetThisTick = 3;

        for (int i = _activeShards.Count - 1; i >= 0; i--)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            {
                _activeShards.RemoveAt(i);
                continue;
            }

            if (isRewinding)
            {
                slot.PrevVelocity = slot.Body.LinearVelocity;
                continue;
            }

            slot.AgeSec += dt;
            if (slot.AudioCooldown > 0f) slot.AudioCooldown -= dt;
            if (slot.EdgeDigitizeCooldown > 0f) slot.EdgeDigitizeCooldown -= dt;

            Vector3 shardPos = slot.Body.GlobalPosition;

            // Crisp hologram edge digitize bursts as tumbling shards cross past the solid concrete core frontier!
            if (plate != null && digitizeBudgetThisTick > 0
                && shardPos.Y > VoidParkY && shardPos.Y <= 12.0f
                && StructuralMeshFactory.IsPastHologramFrontier(shardPos, halfCore))
            {
                bool shouldEmit = !slot.TriggeredEdgeDigitize
                    || (slot.EdgeDigitizePulses < 2 && slot.EdgeDigitizeCooldown <= 0f && shardPos.Y < -1.2f);
                if (shouldEmit)
                {
                    slot.TriggeredEdgeDigitize = true;
                    slot.EdgeDigitizePulses++;
                    slot.EdgeDigitizeCooldown = 0.48f;
                    float fxScale = Mathf.Clamp(slot.BoundingRadius * 1.45f, 0.45f, 1.35f);
                    plate.SpawnDigitizeEffect(shardPos, fxScale);
                    digitizeBudgetThisTick--;
                }
            }

            // Void-fall parking below Y = -40m (retains body for 15s Hold-Ctrl+Z rewind!)
            if (shardPos.Y < VoidParkY)
            {
                _activeShards.RemoveAt(i);
                if (rewind != null)
                {
                    if (!slot.RegisteredWithRewind)
                    {
                        rewind.RegisterTrackedBody(slot.RewindBodyId, slot.Body, "shard");
                        slot.RegisteredWithRewind = true;
                    }
                    rewind.ParkVoidBody(slot.RewindBodyId, slot.Body);
                    slot.State = ShardState.VoidParked;
                    _voidParkedShards.Add(slot);
                }
                else
                {
                    ReturnSlotToPool(slot);
                }
                continue;
            }

            // Detect significant shard collision impact for throttled foley audio + impact dust puffs
            Vector3 curVel = slot.Body.LinearVelocity;
            if (slot.AudioCooldown <= 0f && slot.Body.GetContactCount() > 0)
            {
                float dv = (slot.PrevVelocity - curVel).Length();
                if (dv >= ImpactVelocityThreshold)
                {
                    float energy = 0.5f * slot.RelativeMass * dv * dv;
                    if (energy >= 2.2f)
                    {
                        audio?.PlayImpact(new ImpactAudioEvent(
                            slot.AudioBankId,
                            StructuralMeshFactory.ToNum(shardPos),
                            energy,
                            IsShatter: false
                        ));
                        slot.AudioCooldown = ShardAudioCooldownSec;

                        if (fire != null && dustBudgetThisTick > 0 && dv >= 6.8f && energy >= 10.5f)
                        {
                            float dustIntensity = Mathf.Clamp(energy * 0.032f, 0.25f, 0.85f) * slot.DustIntensityScale;
                            if (dustIntensity >= 0.20f)
                            {
                                fire.SpawnDustPlume(
                                    shardPos + new Vector3(0f, 0.25f, 0f),
                                    Mathf.Clamp(0.85f + slot.BoundingRadius * 1.4f, 0.9f, 2.2f),
                                    dustIntensity,
                                    slot.DustTint
                                );
                                dustBudgetThisTick--;
                            }
                        }
                    }
                }
            }
            slot.PrevVelocity = curVel;

            // Convert settled shards into lightweight persistent static rubble (only on/above baseplate).
            // Keeping fresh settled shards as sleeping tracked rigid bodies for a few seconds preserves
            // smooth reverse trajectories when the player taps/holds Ctrl+Z shortly after a blast.
            if (!slot.Body.Freeze && shardPos.Y > -4.0f)
            {
                bool slowEnough = slot.Body.Sleeping ||
                                  (curVel.LengthSquared() < 0.05f && slot.Body.AngularVelocity.LengthSquared() < 0.12f);
                if (slowEnough)
                {
                    slot.SettleTimer += dt;
                    if (slot.SettleTimer >= settleRequiredSec && slot.AgeSec >= minAgeBeforeRubble)
                    {
                        _activeShards.RemoveAt(i);
                        ConvertShardToStaticRubble(slot);
                        continue;
                    }
                }
                else
                {
                    slot.SettleTimer = 0f;
                }
            }
        }
    }

    private void UpdateVoidParkedShards(bool isRewinding)
    {
        for (int i = _voidParkedShards.Count - 1; i >= 0; i--)
        {
            var slot = _voidParkedShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            {
                // TimeRewind expired and freed this parked shard after 15s grace
                _voidParkedShards.RemoveAt(i);
                continue;
            }

            // If TimeRewind restored this shard above Y = -38m and released rewind, resume live tracking!
            if (!isRewinding && slot.Body.Visible && !slot.Body.Freeze && slot.Body.GlobalPosition.Y > VoidUnparkY)
            {
                _voidParkedShards.RemoveAt(i);
                slot.State = ShardState.Active;
                slot.SettleTimer = 0f;
                slot.PrevVelocity = slot.Body.LinearVelocity;
                _activeShards.Add(slot);
            }
        }
    }

    private void UpdateShrinkingShards(float dt)
    {
        for (int i = _shrinkingShards.Count - 1; i >= 0; i--)
        {
            var slot = _shrinkingShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            {
                _shrinkingShards.RemoveAt(i);
                continue;
            }

            slot.ShrinkTimer += dt;
            float remaining = 1.0f - slot.ShrinkTimer / Mathf.Max(0.02f, slot.ShrinkDuration);
            if (remaining <= 0.02f)
            {
                _shrinkingShards.RemoveAt(i);
                ReturnSlotToPool(slot);
            }
            else
            {
                // GOLDEN RULE: ONLY scale child MeshInstance3D, NEVER RigidBody3D or CollisionShape3D!
                slot.MeshNode.Scale = Vector3.One * remaining;
            }
        }
    }

    private void UpdateStaticRubble(float dt, bool isRewinding, float rewindDelta)
    {
        for (int i = _staticRubble.Count - 1; i >= 0; i--)
        {
            var rub = _staticRubble[i];
            if (!GodotObject.IsInstanceValid(rub.MeshNode))
            {
                _staticRubble.RemoveAt(i);
                continue;
            }

            if (isRewinding)
            {
                rub.AgeSinceConvertSec -= rewindDelta;
                if (rub.AgeSinceConvertSec < 0f)
                {
                    rub.HiddenForRewind = true;
                    rub.MeshNode.Visible = false;
                }
                continue;
            }

            rub.AgeSinceConvertSec += dt;

            if (!rub.Shrinking) continue;

            rub.ShrinkTimer += dt;
            float remaining = 1.0f - rub.ShrinkTimer / Mathf.Max(0.02f, rub.ShrinkDuration);
            if (remaining <= 0.02f)
            {
                rub.MeshNode.QueueFree();
                _staticRubble.RemoveAt(i);
            }
            else
            {
                rub.MeshNode.Scale = Vector3.One * remaining;
            }
        }
    }

    private void ConvertShardToStaticRubble(ShardSlot slot)
    {
        if (GodotObject.IsInstanceValid(slot.Body) && slot.MeshNode.Mesh != null)
        {
            var rubbleMesh = new MeshInstance3D
            {
                Mesh = slot.MeshNode.Mesh,
                GlobalTransform = slot.Body.GlobalTransform,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On
            };
            int surfCount = slot.MeshNode.Mesh.GetSurfaceCount();
            for (int s = 0; s < surfCount; s++)
            {
                rubbleMesh.SetSurfaceOverrideMaterial(s, slot.MeshNode.GetSurfaceOverrideMaterial(s));
            }
            _rubbleRoot.AddChild(rubbleMesh);
            StructuralMeshFactory.ApplyInstanceThermalStress(
                rubbleMesh,
                slot.CharAmount,
                slot.SootAmount,
                slot.Wetness,
                stressRatio: 0f,
                localTriplanar: true,
                damageRatio: slot.IsGlassPane ? 0.55f : 0.35f,
                localTriplanarOffset: slot.LocalOffset
            );

            _staticRubble.Add(new RubbleSlot
            {
                MeshNode = rubbleMesh,
                MaterialId = slot.MaterialId,
                IsGlassPane = slot.IsGlassPane,
                SurfaceRoles = slot.SurfaceRoles,
                BoundingRadius = slot.BoundingRadius,
                AgeSinceConvertSec = 0f,
                HiddenForRewind = false
            });

            EnforceRubbleBudget();
        }

        ReturnSlotToPool(slot);
    }

    private void BeginShardShrinkCull(ShardSlot slot, bool accelerated)
    {
        if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            return;

        UnregisterRewindIfNeeded(slot);

        // GOLDEN RULE: disable collision layer/mask + freeze FIRST, then shrink ONLY child MeshInstance3D!
        slot.Body.CollisionLayer = 0;
        slot.Body.CollisionMask = 0;
        slot.Body.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
        slot.Body.Freeze = true;
        slot.Body.LinearVelocity = Vector3.Zero;
        slot.Body.AngularVelocity = Vector3.Zero;
        slot.Body.Sleeping = true;

        slot.State = ShardState.Shrinking;
        slot.ShrinkTimer = 0f;
        slot.ShrinkDuration = (accelerated || _governorThrottled) ? 0.12f : 0.35f;
        _shrinkingShards.Add(slot);
    }

    private void EnforceActiveBudget(int incomingCount)
    {
        int overflow = (_activeShards.Count + incomingCount) - _maxActiveShards;
        if (overflow <= 0) return;

        int toCull = Math.Min(overflow, _activeShards.Count);
        for (int i = 0; i < toCull; i++)
        {
            // Cull oldest active shards first (FIFO order)
            var oldest = _activeShards[0];
            _activeShards.RemoveAt(0);
            BeginShardShrinkCull(oldest, accelerated: _governorThrottled);
        }
    }

    private void EnforceRubbleBudget()
    {
        int nonShrinking = 0;
        for (int i = 0; i < _staticRubble.Count; i++)
        {
            if (!_staticRubble[i].Shrinking) nonShrinking++;
        }

        int overflow = nonShrinking - _maxStaticRubble;
        if (overflow <= 0) return;

        for (int i = 0; i < _staticRubble.Count && overflow > 0; i++)
        {
            var rub = _staticRubble[i];
            if (!rub.Shrinking)
            {
                rub.Shrinking = true;
                rub.ShrinkTimer = 0f;
                rub.ShrinkDuration = _governorThrottled ? 0.14f : 0.35f;
                overflow--;
            }
        }
    }

    public void ApplyBlastImpulse(BlastEvent blast)
    {
        Vector3 origin = StructuralMeshFactory.ToGodot(blast.WorldOrigin);
        float radius = Mathf.Max(0.5f, blast.Radius * 1.25f);
        float radiusSq = radius * radius;

        for (int i = 0; i < _activeShards.Count; i++)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.Freeze) continue;

            Vector3 delta = slot.Body.GlobalPosition - origin;
            float distSq = delta.LengthSquared();
            if (distSq > radiusSq) continue;

            float dist = Mathf.Sqrt(distSq);
            float falloff = Mathf.Clamp(1.0f - dist / radius, 0f, 1f);
            Vector3 dir = dist > 0.01f ? delta / dist : Vector3.Up;
            dir = (dir + new Vector3(0f, 0.35f, 0f)).Normalized();

            float impulseMag = blast.Impulse * falloff * 0.45f;
            slot.Body.Sleeping = false;
            slot.Body.ApplyCentralImpulse(dir * Mathf.Min(impulseMag, slot.Body.Mass * 32f));
            slot.SettleTimer = 0f;
        }
    }

    public void ApplyFluidImpulseAt(Vector3 worldPos, Vector3 velocity, float strength)
    {
        const float radiusSq = 2.6f * 2.6f;
        Vector3 pushDir = velocity.LengthSquared() > 0.01f ? velocity.Normalized() : Vector3.Forward;

        for (int i = 0; i < _activeShards.Count; i++)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.Freeze) continue;

            float distSq = slot.Body.GlobalPosition.DistanceSquaredTo(worldPos);
            if (distSq > radiusSq) continue;

            float falloff = 1.0f - Mathf.Sqrt(distSq) / 2.6f;
            float force = Mathf.Min(strength * falloff * 0.35f, slot.Body.Mass * 14f);
            slot.Body.Sleeping = false;
            slot.Body.ApplyCentralImpulse((pushDir + new Vector3(0f, 0.12f, 0f)) * force);
            slot.SettleTimer = 0f;
        }
    }

    public void ClearTinyShards()
    {
        for (int i = _activeShards.Count - 1; i >= 0; i--)
        {
            var slot = _activeShards[i];
            if (slot.BoundingRadius <= TinyShardRadiusThreshold || slot.SettleTimer > 0.25f)
            {
                _activeShards.RemoveAt(i);
                BeginShardShrinkCull(slot, accelerated: true);
            }
        }

        for (int i = 0; i < _staticRubble.Count; i++)
        {
            var rub = _staticRubble[i];
            if (!rub.Shrinking)
            {
                rub.Shrinking = true;
                rub.ShrinkTimer = 0f;
                rub.ShrinkDuration = 0.18f;
            }
        }
    }

    public void ClearAll(bool clearRubble = true)
    {
        for (int i = _activeShards.Count - 1; i >= 0; i--)
        {
            ReturnSlotToPool(_activeShards[i]);
        }
        _activeShards.Clear();

        for (int i = _shrinkingShards.Count - 1; i >= 0; i--)
        {
            ReturnSlotToPool(_shrinkingShards[i]);
        }
        _shrinkingShards.Clear();

        for (int i = _voidParkedShards.Count - 1; i >= 0; i--)
        {
            ReturnSlotToPool(_voidParkedShards[i]);
        }
        _voidParkedShards.Clear();

        if (clearRubble)
        {
            for (int i = 0; i < _staticRubble.Count; i++)
            {
                if (GodotObject.IsInstanceValid(_staticRubble[i].MeshNode))
                {
                    _staticRubble[i].MeshNode.QueueFree();
                }
            }
            _staticRubble.Clear();
        }
    }

    public void RefreshMaterials(SandboxDataCatalog catalog)
    {
        for (int i = 0; i < _activeShards.Count; i++)
        {
            var slot = _activeShards[i];
            if (!GodotObject.IsInstanceValid(slot.MeshNode)) continue;
            var spec = catalog.GetMaterial(slot.MaterialId);
            StructuralMeshFactory.ApplySurfaceMaterials(slot.MeshNode, slot.SurfaceRoles, spec, slot.IsGlassPane);
        }

        for (int i = 0; i < _staticRubble.Count; i++)
        {
            var rub = _staticRubble[i];
            if (!GodotObject.IsInstanceValid(rub.MeshNode)) continue;
            var spec = catalog.GetMaterial(rub.MaterialId);
            StructuralMeshFactory.ApplySurfaceMaterials(rub.MeshNode, rub.SurfaceRoles, spec, rub.IsGlassPane);
        }
    }

    // -------------------------------------------------------------------------
    // Pool Slot Management
    // -------------------------------------------------------------------------

    private void PrewarmPool(int count)
    {
        for (int i = 0; i < count; i++)
        {
            _freePool.Push(CreatePooledShardSlot());
        }
    }

    private ShardSlot AcquireShardSlot()
    {
        while (_freePool.Count > 0)
        {
            var slot = _freePool.Pop();
            if (GodotObject.IsInstanceValid(slot.Body) && !slot.Body.IsQueuedForDeletion())
            {
                return slot;
            }
        }

        return CreatePooledShardSlot();
    }

    private ShardSlot CreatePooledShardSlot()
    {
        var body = new RigidBody3D
        {
            Name = "VoronoiShard",
            CollisionLayer = 0,
            CollisionMask = 0,
            FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic,
            Freeze = true,
            Visible = false,
            ContactMonitor = true,
            MaxContactsReported = 2,
            LinearDamp = 0.08f,
            AngularDamp = 0.14f,
            CanSleep = true
        };
        body.AddToGroup("voronoi_shard");

        var meshNode = new MeshInstance3D
        {
            Name = "ShardMesh",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        var shapeNode = new CollisionShape3D
        {
            Name = "ShardShape"
        };

        body.AddChild(meshNode);
        body.AddChild(shapeNode);
        _activeRoot.AddChild(body);

        return new ShardSlot
        {
            Body = body,
            MeshNode = meshNode,
            ShapeNode = shapeNode,
            State = ShardState.Pooled
        };
    }

    private void ReturnSlotToPool(ShardSlot slot)
    {
        UnregisterRewindIfNeeded(slot);

        if (!GodotObject.IsInstanceValid(slot.Body) || slot.Body.IsQueuedForDeletion())
            return;

        slot.Body.CollisionLayer = 0;
        slot.Body.CollisionMask = 0;
        slot.Body.FreezeMode = RigidBody3D.FreezeModeEnum.Kinematic;
        slot.Body.Freeze = true;
        slot.Body.LinearVelocity = Vector3.Zero;
        slot.Body.AngularVelocity = Vector3.Zero;
        slot.Body.Sleeping = true;
        slot.Body.Visible = false;

        // Restore child mesh scale to 1.0 (Body and Shape were never scaled!)
        slot.MeshNode.Scale = Vector3.One;
        slot.MeshNode.Mesh = null;
        slot.ShapeNode.Shape = null;

        slot.State = ShardState.Pooled;
        _freePool.Push(slot);
    }

    private static void UnregisterRewindIfNeeded(ShardSlot slot)
    {
        if (slot.RegisteredWithRewind)
        {
            SandboxServices.Instance?.TimeRewind?.UnregisterTrackedBody(slot.RewindBodyId);
            slot.RegisteredWithRewind = false;
        }
    }
}
