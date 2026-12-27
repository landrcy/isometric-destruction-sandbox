using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Structural;

public readonly struct IslandPieceInit
{
    public GridPos GridPos { get; init; }
    public int RotY { get; init; }
    public string PieceId { get; init; }
    public string MaterialId { get; init; }
    public float CharAmount { get; init; }
    public float SootAmount { get; init; }
    public float Wetness { get; init; }
    public bool GlassIntact { get; init; }
}

/// <summary>
/// Dynamic compound Jolt RigidBody3D formed when an unanchored cluster detaches from the static
/// structural stress graph (or when God-Hand rips a solid piece free).
/// Reads contact impulse &amp; kinetic energy (0.5 * m * v^2) inside _IntegrateForces and shatters
/// bottom/struck constituent pieces into Voronoi shards on heavy ground or building impacts.
/// </summary>
public partial class CompoundIslandBody : RigidBody3D
{
    public const float VoidParkY = -40.0f;
    private const float ContactPieceRadiusSq = 2.65f * 2.65f;
    private const float ImpactAudioCooldownSec = 0.14f;

    private sealed class ConstituentPiece
    {
        public string PieceId = "wall";
        public string MaterialId = "concrete";
        public string AudioBankId = "concrete";
        public int RotY;
        public Transform3D LocalPieceTransform; // Piece bottom-center transform relative to island COM
        public Vector3 LocalCenterOffset;       // Visual center relative to island COM
        public float MassKg;
        public float RelativeMass;
        public float FractureEnergyThreshold;
        public float Hp;
        public float CharAmount;
        public float SootAmount;
        public float Wetness;
        public bool HasGlassPane;
        public bool GlassIntact;
        public bool HadGlassBeforeShatter;
        public bool Shattered;
        public float AgeSinceShatterSec;
        public SurfaceSlotRole[] MainSurfaceRoles = [SurfaceSlotRole.OuterFacade];

        public MeshInstance3D MainMesh = null!;
        public MeshInstance3D? GlassMesh;
        public CollisionShape3D ShapeNode = null!;
    }

    private readonly struct PendingShatter
    {
        public readonly int PieceIndex;
        public readonly Vector3 ImpactImpulse;

        public PendingShatter(int pieceIndex, Vector3 impactImpulse)
        {
            PieceIndex = pieceIndex;
            ImpactImpulse = impactImpulse;
        }
    }

    public int RewindBodyId { get; private set; }
    public bool IsVoidParked { get; private set; }
    public int RemainingPieceCount => _remainingCount;

    private SandboxDataCatalog _catalog = null!;
    private StructuralMeshFactory _meshFactory = null!;
    private FracturePool _fracturePool = null!;
    private readonly List<ConstituentPiece> _pieces = new(16);
    private readonly List<PendingShatter> _pendingShatters = new(8);
    private readonly HashSet<int> _queuedIndices = new(8);

    private int _remainingCount;
    private Vector3 _prevLinearVelocity;
    private Vector3 _prevAngularVelocity;
    private float _audioCooldown;
    private float _spawnGraceSec = 0.08f;
    private float _prevRewindBufferedSec;
    private bool _parkedEmptyForRewind;
    private float _emptyAgeSec;
    private bool _triggeredEdgeDigitize;
    private float _edgeDigitizeCooldown;
    private int _edgeDigitizePulses;
    private bool _disposed;

    public event Action<CompoundIslandBody>? IslandDisposed;

    public void Initialize(
        int rewindBodyId,
        ReadOnlySpan<IslandPieceInit> pieces,
        Vector3 initialImpulse,
        float gridSizeMeters,
        SandboxDataCatalog catalog,
        StructuralMeshFactory meshFactory,
        FracturePool fracturePool)
    {
        RewindBodyId = rewindBodyId;
        _catalog = catalog;
        _meshFactory = meshFactory;
        _fracturePool = fracturePool;

        Name = $"CompoundIsland_{rewindBodyId}";
        CollisionLayer = StructuralLayers.CompoundIsland;
        CollisionMask = StructuralLayers.IslandMask;
        ContactMonitor = true;
        MaxContactsReported = 12;
        LinearDamp = 0.05f;
        AngularDamp = 0.08f;
        CanSleep = true;
        AddToGroup("compound_island");
        SetMeta("is_compound_island", true);

        // Pass 1: Compute true mass-weighted center of mass so multi-story chunks tip & topple realistically
        Vector3 weightedSum = Vector3.Zero;
        float totalMassKg = 0f;
        var pieceMasses = new float[pieces.Length];
        var pieceCenters = new Vector3[pieces.Length];

        for (int i = 0; i < pieces.Length; i++)
        {
            var p = pieces[i];
            var spec = catalog.GetPiece(p.PieceId);
            var mat = catalog.GetMaterial(p.MaterialId);
            float relMass = Mathf.Max(0.15f, mat.MassMultiplier * spec.MassScale);
            float massKg = Mathf.Max(12f, relMass * 120f);
            float halfH = (spec.SizeMeters.Length > 1 ? spec.SizeMeters[1] : gridSizeMeters) * 0.5f;

            Vector3 basePos = StructuralMeshFactory.ToGodot(p.GridPos.ToWorldBase(gridSizeMeters));
            Vector3 center = basePos + new Vector3(0f, halfH, 0f);

            pieceMasses[i] = massKg;
            pieceCenters[i] = center;
            weightedSum += center * massKg;
            totalMassKg += massKg;
        }

        Vector3 centerOfMass = totalMassKg > 0.01f ? weightedSum / totalMassKg : Vector3.Zero;
        GlobalTransform = new Transform3D(Basis.Identity, centerOfMass);
        ResetPhysicsInterpolation();
        Mass = Mathf.Max(15f, totalMassKg);

        // Pass 2: Attach constituent piece meshes & Jolt collision shapes relative to center of mass
        for (int i = 0; i < pieces.Length; i++)
        {
            var p = pieces[i];
            var spec = catalog.GetPiece(p.PieceId);
            var mat = catalog.GetMaterial(p.MaterialId);
            var tmpl = meshFactory.GetIntactTemplate(spec);

            Vector3 baseWorld = StructuralMeshFactory.ToGodot(p.GridPos.ToWorldBase(gridSizeMeters));
            Basis rotBasis = Basis.FromEuler(new Vector3(0f, StructuralMeshFactory.RotYToRadians(p.RotY), 0f));
            Transform3D localPieceXform = new(rotBasis, baseWorld - centerOfMass);

            var meshInst = new MeshInstance3D
            {
                Name = $"PieceMesh_{i}",
                Mesh = tmpl.MainMesh,
                Transform = localPieceXform * tmpl.MainTransform,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On
            };
            StructuralMeshFactory.ApplySurfaceMaterials(meshInst, tmpl.MainSurfaceRoles, mat, isGlassPane: false);
            AddChild(meshInst);
            StructuralMeshFactory.ApplyInstanceThermalStress(meshInst, p.CharAmount, p.SootAmount, p.Wetness, 0f, localTriplanar: true);

            bool pieceHasGlass = (spec.HasGlassPane || tmpl.GlassPaneMesh != null) && tmpl.GlassPaneMesh != null;
            MeshInstance3D? glassInst = null;
            if (pieceHasGlass && p.GlassIntact)
            {
                glassInst = new MeshInstance3D
                {
                    Name = $"GlassPane_{i}",
                    Mesh = tmpl.GlassPaneMesh,
                    Transform = localPieceXform * tmpl.GlassTransform,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
                };
                StructuralMeshFactory.ApplySurfaceMaterials(glassInst, null, mat, isGlassPane: true);
                AddChild(glassInst);
                StructuralMeshFactory.ApplyInstanceThermalStress(glassInst, 0f, p.SootAmount * 0.5f, p.Wetness, 0f, localTriplanar: true);
            }

            var shapeNode = new CollisionShape3D
            {
                Name = $"PieceShape_{i}",
                Shape = tmpl.CollisionShape,
                Transform = localPieceXform * tmpl.ShapeTransform
            };
            AddChild(shapeNode);

            float relMass = Mathf.Max(0.15f, mat.MassMultiplier * spec.MassScale);
            float charWeakening = Mathf.Clamp(1.0f - 0.55f * p.CharAmount, 0.25f, 1.0f);

            _pieces.Add(new ConstituentPiece
            {
                PieceId = spec.Id,
                MaterialId = mat.Id,
                AudioBankId = mat.AudioBankId,
                RotY = p.RotY,
                LocalPieceTransform = localPieceXform,
                LocalCenterOffset = pieceCenters[i] - centerOfMass,
                MassKg = pieceMasses[i],
                RelativeMass = relMass,
                FractureEnergyThreshold = Mathf.Max(4f, mat.FractureEnergyThreshold * charWeakening),
                Hp = Mathf.Max(10f, mat.BaseHp * charWeakening),
                CharAmount = p.CharAmount,
                SootAmount = p.SootAmount,
                Wetness = p.Wetness,
                HasGlassPane = pieceHasGlass,
                GlassIntact = pieceHasGlass && p.GlassIntact,
                MainSurfaceRoles = tmpl.MainSurfaceRoles,
                MainMesh = meshInst,
                GlassMesh = glassInst,
                ShapeNode = shapeNode
            });
        }

        _remainingCount = _pieces.Count;

        // Apply initial detachment velocity & gentle tipping angular kick so towers lean dramatically
        if (initialImpulse.LengthSquared() > 0.001f)
        {
            Vector3 clampedVel = initialImpulse.Length() > 28f
                ? initialImpulse.Normalized() * 28f
                : initialImpulse;
            LinearVelocity = clampedVel;
            Vector3 tipAxis = Vector3.Up.Cross(clampedVel);
            if (tipAxis.LengthSquared() > 0.01f)
            {
                AngularVelocity = tipAxis.Normalized() * Mathf.Clamp(clampedVel.Length() * 0.14f, 0.2f, 2.2f);
            }
        }
        else if (_pieces.Count >= 2)
        {
            // Subtle organic lean on pure gravity detachment
            AngularVelocity = new Vector3(0.18f, 0f, -0.14f);
        }

        _prevLinearVelocity = LinearVelocity;
        _prevAngularVelocity = AngularVelocity;

        SandboxServices.Instance?.TimeRewind?.RegisterTrackedBody(RewindBodyId, this, "island");
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (_disposed || Freeze || _remainingCount <= 0) return;
        if (SandboxServices.Instance?.TimeRewind is { IsRewinding: true }) return;

        int contactCount = state.GetContactCount();
        if (contactCount > 0 && _spawnGraceSec <= 0f)
        {
            Transform3D bodyXform = state.Transform;
            float islandWeightScale = Mathf.Clamp(1.0f + (_remainingCount - 1) * 0.08f, 1.0f, 1.85f);
            float maxEnergyThisTick = 0f;
            Vector3 maxEnergyPos = bodyXform.Origin;
            string loudestBank = "concrete";
            bool anyShattered = false;

            for (int c = 0; c < contactCount; c++)
            {
                Vector3 contactWorld = state.GetContactColliderPosition(c);
                Vector3 contactLocal = state.GetContactLocalPosition(c);
                Vector3 contactNormal = state.GetContactLocalNormal(c);
                Vector3 contactImpulse = state.GetContactImpulse(c);

                // Compute pre-impact approach velocity at the contact lever arm (including rotational slam!)
                Vector3 leverArm = contactLocal;
                Vector3 pointPreVel = _prevLinearVelocity + _prevAngularVelocity.Cross(leverArm);
                float approachSpeed = Mathf.Max(0f, -pointPreVel.Dot(contactNormal));
                float impulseSpeed = contactImpulse.Length() / Mathf.Max(1f, Mass);
                float impactSpeed = Mathf.Max(approachSpeed, impulseSpeed * 1.15f);

                if (impactSpeed < 2.2f) continue;

                // Evaluate struck constituent pieces closest to this contact point
                int closestIdx = -1;
                float closestDistSq = float.MaxValue;

                for (int pIdx = 0; pIdx < _pieces.Count; pIdx++)
                {
                    var piece = _pieces[pIdx];
                    if (piece.Shattered || _queuedIndices.Contains(pIdx)) continue;

                    Vector3 pieceWorldCenter = bodyXform * piece.LocalCenterOffset;
                    float distSq = pieceWorldCenter.DistanceSquaredTo(contactWorld);

                    if (distSq < closestDistSq)
                    {
                        closestDistSq = distSq;
                        closestIdx = pIdx;
                    }

                    if (distSq <= ContactPieceRadiusSq)
                    {
                        // Kinetic impact energy: 0.5 * m * v^2 calibrated against MaterialSpec.FractureEnergyThreshold
                        float kineticEnergy = 0.5f * piece.RelativeMass * impactSpeed * impactSpeed * islandWeightScale;
                        if (kineticEnergy > maxEnergyThisTick)
                        {
                            maxEnergyThisTick = kineticEnergy;
                            maxEnergyPos = pieceWorldCenter;
                            loudestBank = piece.AudioBankId;
                        }

                        if (kineticEnergy >= piece.FractureEnergyThreshold)
                        {
                            Vector3 scatter = contactNormal * Mathf.Clamp(impactSpeed * 0.25f, 0.8f, 5.0f);
                            _queuedIndices.Add(pIdx);
                            _pendingShatters.Add(new PendingShatter(pIdx, scatter));
                            anyShattered = true;
                        }
                    }
                }

                // If contact happened at a corner slightly further than radius, still check the closest piece
                if (!anyShattered && closestIdx >= 0 && !_queuedIndices.Contains(closestIdx))
                {
                    var piece = _pieces[closestIdx];
                    float kineticEnergy = 0.5f * piece.RelativeMass * impactSpeed * impactSpeed * islandWeightScale;
                    if (kineticEnergy > maxEnergyThisTick)
                    {
                        maxEnergyThisTick = kineticEnergy;
                        maxEnergyPos = bodyXform * piece.LocalCenterOffset;
                        loudestBank = piece.AudioBankId;
                    }
                    if (kineticEnergy >= piece.FractureEnergyThreshold)
                    {
                        Vector3 scatter = contactNormal * Mathf.Clamp(impactSpeed * 0.25f, 0.8f, 5.0f);
                        _queuedIndices.Add(closestIdx);
                        _pendingShatters.Add(new PendingShatter(closestIdx, scatter));
                        anyShattered = true;
                    }
                }
            }

            if (maxEnergyThisTick >= 8.0f && _audioCooldown <= 0f)
            {
                SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
                    loudestBank,
                    StructuralMeshFactory.ToNum(maxEnergyPos),
                    maxEnergyThisTick,
                    IsShatter: anyShattered
                ));
                _audioCooldown = ImpactAudioCooldownSec;

                if (anyShattered && maxEnergyThisTick >= 45f)
                {
                    float trauma = Mathf.Clamp(maxEnergyThisTick / 260f, 0.08f, 0.42f);
                    SandboxServices.Instance?.Camera?.AddTrauma(trauma);
                }
            }
        }

        _prevLinearVelocity = state.LinearVelocity;
        _prevAngularVelocity = state.AngularVelocity;
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_disposed) return;

        float dt = (float)delta;
        if (_spawnGraceSec > 0f) _spawnGraceSec -= dt;
        if (_audioCooldown > 0f) _audioCooldown -= dt;

        ITimeRewindEngine? rewind = SandboxServices.Instance?.TimeRewind;
        bool isRewinding = rewind is { IsRewinding: true };
        float curBuffered = rewind?.BufferedSeconds ?? 0f;
        float rewindDelta = isRewinding
            ? Mathf.Max(0f, _prevRewindBufferedSec - curBuffered)
            : 0f;
        _prevRewindBufferedSec = curBuffered;

        if (isRewinding)
        {
            _pendingShatters.Clear();
            _queuedIndices.Clear();

            // Reassemble constituent pieces whose shatter timestamp is crossed backwards during rewind!
            for (int i = 0; i < _pieces.Count; i++)
            {
                var piece = _pieces[i];
                if (!piece.Shattered) continue;

                piece.AgeSinceShatterSec -= rewindDelta;
                if (piece.AgeSinceShatterSec < 0f)
                {
                    piece.Shattered = false;
                    piece.AgeSinceShatterSec = 0f;
                    _remainingCount++;

                    if (GodotObject.IsInstanceValid(piece.MainMesh)) piece.MainMesh.Visible = true;
                    if (piece.HadGlassBeforeShatter)
                    {
                        piece.GlassIntact = true;
                        if (piece.GlassMesh != null && GodotObject.IsInstanceValid(piece.GlassMesh))
                            piece.GlassMesh.Visible = true;
                    }
                    if (GodotObject.IsInstanceValid(piece.ShapeNode)) piece.ShapeNode.Disabled = false;
                    Mass = Mathf.Max(12f, Mass + piece.MassKg);
                }
            }

            if (_parkedEmptyForRewind && _remainingCount > 0)
            {
                _parkedEmptyForRewind = false;
                _emptyAgeSec = 0f;
            }
            return;
        }

        // Advance shatter ages during live play so rewind knows exact elapsed time since each shatter
        for (int i = 0; i < _pieces.Count; i++)
        {
            if (_pieces[i].Shattered) _pieces[i].AgeSinceShatterSec += dt;
        }

        if (_parkedEmptyForRewind)
        {
            _emptyAgeSec += dt;
            if (_emptyAgeSec >= 16.0f)
            {
                DisposeIsland();
            }
            return;
        }

        // Flush deferred piece shatters outside _IntegrateForces (100% Jolt-safe shape mutation!)
        if (_pendingShatters.Count > 0)
        {
            ProcessPendingShatters();
            if (_disposed) return;
        }

        if (_edgeDigitizeCooldown > 0f) _edgeDigitizeCooldown -= dt;

        // Hologram edge digitize effect as tumbling compound islands drop past the glowing frontier!
        Vector3 islandPos = GlobalPosition;
        var plate = SandboxServices.Instance?.TestbedPlate;
        if (plate != null && !IsVoidParked && islandPos.Y > VoidParkY && islandPos.Y <= 16.0f)
        {
            float halfCore = StructuralMeshFactory.GetSolidCoreHalfExtent();
            if (StructuralMeshFactory.IsPastHologramFrontier(islandPos, halfCore))
            {
                bool emit = !_triggeredEdgeDigitize
                    || (_edgeDigitizePulses < 4 && _edgeDigitizeCooldown <= 0f && islandPos.Y < 4.0f);
                if (emit)
                {
                    _triggeredEdgeDigitize = true;
                    _edgeDigitizePulses++;
                    _edgeDigitizeCooldown = 0.28f;
                    float fxScale = Mathf.Clamp(1.35f + _remainingCount * 0.22f, 1.35f, 3.6f);
                    plate.SpawnDigitizeEffect(islandPos, fxScale);
                }
            }
        }

        // Void-fall parking below Y = -40m for 15s Hold-Ctrl+Z recovery
        if (!IsVoidParked && islandPos.Y < VoidParkY)
        {
            if (rewind != null)
            {
                IsVoidParked = true;
                rewind.ParkVoidBody(RewindBodyId, this);
            }
            else
            {
                DisposeIsland();
            }
        }
        else if (IsVoidParked && Visible && !Freeze && islandPos.Y > FracturePool.VoidUnparkY)
        {
            IsVoidParked = false;
        }
    }

    /// <summary>
    /// Called by StructuralEngine when Hold-Ctrl+Z releases so any island re-populated during rewind
    /// restores live Jolt collision layers cleanly and avoids false velocity-jump impacts.
    /// </summary>
    public void OnRewindCommitted()
    {
        if (_disposed) return;
        _prevLinearVelocity = LinearVelocity;
        _prevAngularVelocity = AngularVelocity;
        _spawnGraceSec = 0.10f;

        if (!_parkedEmptyForRewind && _remainingCount > 0 && Visible && !IsVoidParked)
        {
            CollisionLayer = StructuralLayers.CompoundIsland;
            CollisionMask = StructuralLayers.IslandMask;
        }
    }

    private void ProcessPendingShatters()
    {
        Transform3D bodyXform = GlobalTransform;
        Vector3 curLinVel = _prevLinearVelocity;
        Vector3 curAngVel = _prevAngularVelocity;
        IElementalFireEngine? fire = SandboxServices.Instance?.ElementalFire;
        Vector3 dustCenterAccum = Vector3.Zero;
        Color dustTintAccum = new(0f, 0f, 0f, 0f);
        float dustWeightSum = 0f;
        int shatteredNow = 0;

        for (int i = 0; i < _pendingShatters.Count; i++)
        {
            var item = _pendingShatters[i];
            if (item.PieceIndex < 0 || item.PieceIndex >= _pieces.Count) continue;

            var piece = _pieces[item.PieceIndex];
            if (piece.Shattered) continue;
            piece.Shattered = true;
            piece.AgeSinceShatterSec = 0f;
            piece.HadGlassBeforeShatter = piece.HasGlassPane && piece.GlassIntact;
            _remainingCount--;
            shatteredNow++;

            var spec = _catalog.GetPiece(piece.PieceId);
            var mat = _catalog.GetMaterial(piece.MaterialId);
            Transform3D pieceWorldXform = bodyXform * piece.LocalPieceTransform;

            _fracturePool.SpawnPieceFracture(
                spec,
                mat,
                pieceWorldXform,
                curLinVel,
                curAngVel,
                item.ImpactImpulse,
                piece.CharAmount,
                piece.SootAmount,
                piece.Wetness
            );

            if (piece.HasGlassPane && piece.GlassIntact)
            {
                piece.GlassIntact = false;
                var intactTmpl = _meshFactory.GetIntactTemplate(spec);
                _fracturePool.SpawnGlassPaneFracture(
                    _catalog.GetMaterial("glass"),
                    pieceWorldXform,
                    item.ImpactImpulse * 1.35f,
                    outSpawnedBodyIds: null,
                    glassBounds: intactTmpl.GlassAabb
                );
            }

            float dScale = StructuralMeshFactory.GetMaterialDustIntensityScale(mat);
            dustCenterAccum += bodyXform * piece.LocalCenterOffset;
            dustTintAccum += StructuralMeshFactory.GetMaterialDustTint(mat) * dScale;
            dustWeightSum += dScale;

            // Hide & disable instead of immediate QueueFree so 15s Hold-Ctrl+Z can reassemble shattered pieces!
            if (GodotObject.IsInstanceValid(piece.MainMesh)) piece.MainMesh.Visible = false;
            if (piece.GlassMesh != null && GodotObject.IsInstanceValid(piece.GlassMesh)) piece.GlassMesh.Visible = false;
            if (GodotObject.IsInstanceValid(piece.ShapeNode)) piece.ShapeNode.Disabled = true;

            Mass = Mathf.Max(8f, Mass - piece.MassKg);
        }

        if (fire != null && shatteredNow > 0 && dustWeightSum > 0.1f)
        {
            Vector3 avgPos = dustCenterAccum / shatteredNow;
            Color avgTint = new(
                Mathf.Clamp(dustTintAccum.R / dustWeightSum, 0.1f, 1.0f),
                Mathf.Clamp(dustTintAccum.G / dustWeightSum, 0.1f, 1.0f),
                Mathf.Clamp(dustTintAccum.B / dustWeightSum, 0.1f, 1.0f),
                1.0f
            );
            float radius = Mathf.Clamp(1.8f + shatteredNow * 0.55f, 1.8f, 4.8f);
            float intensity = Mathf.Clamp((0.55f + shatteredNow * 0.22f) * (dustWeightSum / shatteredNow), 0.35f, 1.5f);
            fire.SpawnDustPlume(avgPos + new Vector3(0f, 0.4f, 0f), radius, intensity, avgTint);
        }

        _pendingShatters.Clear();
        _queuedIndices.Clear();

        if (_remainingCount <= 0)
        {
            if (SandboxServices.Instance?.TimeRewind != null)
            {
                // Keep hidden & frozen for the 15s rewind grace window before final cleanup
                _parkedEmptyForRewind = true;
                _emptyAgeSec = 0f;
                CollisionLayer = 0;
                CollisionMask = 0;
                FreezeMode = FreezeModeEnum.Kinematic;
                Freeze = true;
                LinearVelocity = Vector3.Zero;
                AngularVelocity = Vector3.Zero;
                Visible = false;
            }
            else
            {
                DisposeIsland();
            }
        }
    }

    public void ApplyBlast(BlastEvent blast)
    {
        if (_disposed || IsVoidParked || Freeze) return;

        Vector3 blastPos = StructuralMeshFactory.ToGodot(blast.WorldOrigin);
        float effRadius = Mathf.Max(0.5f, blast.Radius + 1.4f);
        float effRadiusSq = effRadius * effRadius;
        Transform3D bodyXform = GlobalTransform;

        Vector3 totalPush = Vector3.Zero;
        int hitCount = 0;

        for (int i = 0; i < _pieces.Count; i++)
        {
            var piece = _pieces[i];
            if (piece.Shattered || _queuedIndices.Contains(i)) continue;

            Vector3 pWorld = bodyXform * piece.LocalCenterOffset;
            Vector3 delta = pWorld - blastPos;
            float distSq = delta.LengthSquared();
            if (distSq > effRadiusSq) continue;

            float dist = Mathf.Sqrt(distSq);
            float falloff = Mathf.Pow(Mathf.Clamp(1.0f - dist / effRadius, 0f, 1f), 1.3f);
            Vector3 dir = dist > 0.01f ? delta / dist : Vector3.Up;
            dir = (dir + new Vector3(0f, 0.3f, 0f)).Normalized();

            float dmg = blast.StructuralDamage * falloff;
            piece.Hp -= dmg;
            totalPush += dir * (blast.Impulse * falloff * 0.55f);
            hitCount++;

            if (piece.Hp <= 0f)
            {
                Vector3 imp = dir * Mathf.Clamp(blast.Impulse * falloff / Mathf.Max(1f, piece.RelativeMass * 12f), 3f, 34f);
                _queuedIndices.Add(i);
                _pendingShatters.Add(new PendingShatter(i, imp));
            }
            else if (GodotObject.IsInstanceValid(piece.MainMesh))
            {
                float maxHp = Mathf.Max(10f, _catalog.GetMaterial(piece.MaterialId).BaseHp);
                float dmgRatio = Mathf.Clamp(1.0f - piece.Hp / maxHp, 0f, 1f);
                piece.MainMesh.SetInstanceShaderParameter("u_damage_ratio", dmgRatio);
            }
        }

        if (hitCount > 0)
        {
            Sleeping = false;
            ApplyCentralImpulse(totalPush / hitCount);
        }
    }

    public void ApplyFluidImpulseAt(Vector3 worldPos, Vector3 velocity, float strength)
    {
        if (_disposed || IsVoidParked || Freeze) return;

        float distSq = GlobalPosition.DistanceSquaredTo(worldPos);
        if (distSq > 16.0f) return;

        // Shatter intact window panes on compound islands when sprayed with high-pressure water hose!
        if (strength >= (SandboxServices.Instance?.Catalog.Tools.Water.GlassShatterImpulse ?? 18f))
        {
            Transform3D bodyXform = GlobalTransform;
            for (int i = 0; i < _pieces.Count; i++)
            {
                var p = _pieces[i];
                if (p.Shattered || !p.HasGlassPane || !p.GlassIntact) continue;
                Vector3 pWorld = bodyXform * p.LocalCenterOffset;
                if (pWorld.DistanceSquaredTo(worldPos) <= 4.5f)
                {
                    p.GlassIntact = false;
                    if (p.GlassMesh != null && GodotObject.IsInstanceValid(p.GlassMesh))
                    {
                        p.GlassMesh.Visible = false;
                    }
                    var intactTmpl = _meshFactory.GetIntactTemplate(_catalog.GetPiece(p.PieceId));
                    _fracturePool.SpawnGlassPaneFracture(
                        _catalog.GetMaterial("glass"),
                        bodyXform * p.LocalPieceTransform,
                        velocity.Normalized() * Mathf.Clamp(strength * 0.25f, 3f, 12f),
                        outSpawnedBodyIds: null,
                        glassBounds: intactTmpl.GlassAabb
                    );
                    SandboxServices.Instance?.Audio?.PlayImpact(new ImpactAudioEvent(
                        "glass",
                        StructuralMeshFactory.ToNum(pWorld),
                        strength,
                        IsShatter: true
                    ));
                }
            }
        }

        Vector3 pushDir = velocity.LengthSquared() > 0.01f ? velocity.Normalized() : Vector3.Forward;
        Sleeping = false;
        ApplyCentralImpulse(pushDir * Mathf.Min(strength * 0.35f, Mass * 6f));
    }

    public void RefreshMaterials(SandboxDataCatalog catalog)
    {
        if (_disposed) return;

        for (int i = 0; i < _pieces.Count; i++)
        {
            var p = _pieces[i];
            if (p.Shattered) continue;
            var spec = catalog.GetMaterial(p.MaterialId);
            if (GodotObject.IsInstanceValid(p.MainMesh))
            {
                StructuralMeshFactory.ApplySurfaceMaterials(p.MainMesh, p.MainSurfaceRoles, spec, isGlassPane: false);
            }
            if (p.GlassMesh != null && GodotObject.IsInstanceValid(p.GlassMesh))
            {
                StructuralMeshFactory.ApplySurfaceMaterials(p.GlassMesh, null, spec, isGlassPane: true);
            }
        }
    }

    public void ForceCleanup()
    {
        DisposeIsland();
    }

    private void DisposeIsland()
    {
        if (_disposed) return;
        _disposed = true;
        SandboxServices.Instance?.TimeRewind?.UnregisterTrackedBody(RewindBodyId);
        IslandDisposed?.Invoke(this);
        QueueFree();
    }
}
