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

public readonly struct SplitPieceTransfer
{
    public GridPos GridPos { get; init; }
    public int RotY { get; init; }
    public string PieceId { get; init; }
    public string MaterialId { get; init; }
    public Transform3D ParentLocalPieceTransform { get; init; }
    public Vector3 ParentLocalCenterOffset { get; init; }
    public float MassKg { get; init; }
    public float RelativeMass { get; init; }
    public float Hp { get; init; }
    public float CharAmount { get; init; }
    public float SootAmount { get; init; }
    public float Wetness { get; init; }
    public bool GlassIntact { get; init; }
}

/// <summary>
/// Dynamic compound Jolt RigidBody3D formed when an unanchored cluster detaches from the static
/// structural stress graph (or splits off an existing collapsing island).
/// Reads contact impulse &amp; kinetic energy (0.5 * m * v^2) inside _IntegrateForces, shatters
/// crushed pieces, snaps weak 1-connection joints on heavy slam, and splits disconnected
/// sub-clusters into independent tilting/tumbling RigidBody3D sub-islands.
/// </summary>
public partial class CompoundIslandBody : RigidBody3D
{
    public const float VoidParkY = -40.0f;
    private const float ContactPieceRadiusSq = 2.65f * 2.65f;
    private const float HeavyContactPieceRadiusSq = 3.35f * 3.35f;
    private const float ImpactAudioCooldownSec = 0.14f;

    private static readonly GridPos[] NeighborOffsets =
    [
        new(1, 0, 0),  // 0: +X
        new(-1, 0, 0), // 1: -X
        new(0, 1, 0),  // 2: +Y
        new(0, -1, 0), // 3: -Y
        new(0, 0, 1),  // 4: +Z
        new(0, 0, -1)  // 5: -Z
    ];

    private static readonly int[] OppositeDir = [1, 0, 3, 2, 5, 4];

    private sealed class ConstituentPiece
    {
        public GridPos GridPos;
        public byte BrokenBondMask;
        public string PieceId = "wall";
        public string MaterialId = "concrete";
        public string AudioBankId = "concrete";
        public int RotY;
        public Transform3D LocalPieceTransform; // Piece bottom-center transform relative to island origin
        public Vector3 LocalCenterOffset;       // Visual center relative to island origin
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
    public int SplitDepth { get; private set; }

    /// <summary>
    /// Callback wired by StructuralEngine to spawn a newly separated connected component as an
    /// independent rewind-tracked CompoundIslandBody (returns null if island budget is full).
    /// </summary>
    public Func<CompoundIslandBody, List<SplitPieceTransfer>, Transform3D, Vector3, Vector3, CompoundIslandBody?>? SpawnSplitSubIsland;

    private SandboxDataCatalog _catalog = null!;
    private StructuralMeshFactory _meshFactory = null!;
    private FracturePool _fracturePool = null!;
    private readonly List<ConstituentPiece> _pieces = new(16);
    private readonly List<PendingShatter> _pendingShatters = new(8);
    private readonly HashSet<int> _queuedIndices = new(8);

    private int _remainingCount;
    private Vector3 _prevLinearVelocity;
    private Vector3 _prevAngularVelocity;
    private Vector3 _lastImpactWorldPos;
    private float _lastImpactSpeed;
    private bool _pendingSplitCheck;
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
        FracturePool fracturePool,
        Vector3? supportVoidWorldPos = null)
    {
        RewindBodyId = rewindBodyId;
        SplitDepth = 0;
        _catalog = catalog;
        _meshFactory = meshFactory;
        _fracturePool = fracturePool;

        SetupCommonBodyProperties();

        // Pass 1: Compute true mass-weighted center of mass & spatial bounds for realistic overturning torque
        Vector3 weightedSum = Vector3.Zero;
        float totalMassKg = 0f;
        var pieceMasses = new float[pieces.Length];
        var pieceCenters = new Vector3[pieces.Length];
        Vector3 minB = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 maxB = new(float.MinValue, float.MinValue, float.MinValue);

        for (int i = 0; i < pieces.Length; i++)
        {
            var p = pieces[i];
            var spec = catalog.GetPiece(p.PieceId);
            var mat = catalog.GetMaterial(p.MaterialId);
            float relMass = Mathf.Max(0.15f, mat.MassMultiplier * spec.MassScale);
            float massKg = Mathf.Max(14f, relMass * 135f);
            float halfH = (spec.SizeMeters.Length > 1 ? spec.SizeMeters[1] : gridSizeMeters) * 0.5f;

            Vector3 basePos = StructuralMeshFactory.ToGodot(p.GridPos.ToWorldBase(gridSizeMeters));
            Vector3 center = basePos + new Vector3(0f, halfH, 0f);

            pieceMasses[i] = massKg;
            pieceCenters[i] = center;
            weightedSum += center * massKg;
            totalMassKg += massKg;
            minB = minB.Min(center);
            maxB = maxB.Max(center);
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
            Vector3 baseWorld = StructuralMeshFactory.ToGodot(p.GridPos.ToWorldBase(gridSizeMeters));
            Basis rotBasis = Basis.FromEuler(new Vector3(0f, StructuralMeshFactory.RotYToRadians(p.RotY), 0f));
            Transform3D localPieceXform = new(rotBasis, baseWorld - centerOfMass);

            float relMass = Mathf.Max(0.15f, mat.MassMultiplier * spec.MassScale);
            float charWeakening = Mathf.Clamp(1.0f - 0.55f * p.CharAmount, 0.25f, 1.0f);
            float hp = Mathf.Max(10f, mat.BaseHp * charWeakening);

            AddConstituentPiece(
                i,
                p.GridPos,
                p.RotY,
                spec,
                mat,
                localPieceXform,
                pieceCenters[i] - centerOfMass,
                pieceMasses[i],
                relMass,
                hp,
                p.CharAmount,
                p.SootAmount,
                p.Wetness,
                p.GlassIntact
            );
        }

        _remainingCount = _pieces.Count;
        ApplyDominantMaterialPhysics();

        // Apply physically-calibrated detachment velocity & eccentric overturning torque toward the failed-support void
        Vector3 initLin = Vector3.Zero;
        Vector3 initAng = Vector3.Zero;

        if (initialImpulse.LengthSquared() > 0.001f)
        {
            initLin = initialImpulse.Length() > 28f
                ? initialImpulse.Normalized() * 28f
                : initialImpulse;
            Vector3 tipAxis = Vector3.Up.Cross(initLin);
            if (tipAxis.LengthSquared() > 0.01f)
            {
                initAng = tipAxis.Normalized() * Mathf.Clamp(initLin.Length() * 0.14f, 0.25f, 2.2f);
            }
        }

        if (supportVoidWorldPos.HasValue && _pieces.Count >= 2)
        {
            Vector3 toVoid = new(supportVoidWorldPos.Value.X - centerOfMass.X, 0f, supportVoidWorldPos.Value.Z - centerOfMass.Z);
            float horizDist = toVoid.Length();
            if (horizDist > 0.25f)
            {
                Vector3 tipDir = toVoid / horizDist;
                // Right-hand rule: Vector3.Up.Cross(tipDir) tilts the TOP of the building directly toward tipDir!
                Vector3 tipAxis = Vector3.Up.Cross(tipDir).Normalized();
                float hSpan = Mathf.Max(1.0f, maxB.Y - minB.Y);
                float wSpan = Mathf.Max(2.0f, Mathf.Max(maxB.X - minB.X, maxB.Z - minB.Z));
                float eccentricity = Mathf.Clamp(horizDist / wSpan, 0.20f, 1.4f);
                float tipSpeed = Mathf.Clamp(0.48f + eccentricity * 0.62f + (hSpan / 18.0f) * 0.35f, 0.50f, 1.55f);

                initAng += tipAxis * tipSpeed;
                initLin += tipDir * Mathf.Clamp(0.45f + eccentricity * 0.75f, 0.45f, 1.45f);
            }
        }
        else if (initAng.LengthSquared() < 0.01f && _pieces.Count >= 2)
        {
            initAng = new Vector3(0.32f, 0f, -0.24f);
        }

        LinearVelocity = initLin;
        AngularVelocity = initAng;
        _prevLinearVelocity = LinearVelocity;
        _prevAngularVelocity = AngularVelocity;

        SandboxServices.Instance?.TimeRewind?.RegisterTrackedBody(RewindBodyId, this, "island");
    }

    /// <summary>
    /// Initializes a newly split-off connected sub-cluster directly from a parent island's
    /// live world transform and velocity so disconnected parts immediately tilt &amp; fall independently.
    /// </summary>
    public void InitializeFromSplit(
        int rewindBodyId,
        int splitDepth,
        List<SplitPieceTransfer> pieces,
        Transform3D worldTransform,
        Vector3 parentLocalSubCom,
        Vector3 initialLinearVel,
        Vector3 initialAngularVel,
        SandboxDataCatalog catalog,
        StructuralMeshFactory meshFactory,
        FracturePool fracturePool)
    {
        RewindBodyId = rewindBodyId;
        SplitDepth = splitDepth;
        _catalog = catalog;
        _meshFactory = meshFactory;
        _fracturePool = fracturePool;

        SetupCommonBodyProperties();
        _spawnGraceSec = 0.06f;

        GlobalTransform = worldTransform;
        ResetPhysicsInterpolation();

        float totalMassKg = 0f;
        for (int i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            var spec = catalog.GetPiece(p.PieceId);
            var mat = catalog.GetMaterial(p.MaterialId);
            Transform3D localPieceXform = new(
                p.ParentLocalPieceTransform.Basis,
                p.ParentLocalPieceTransform.Origin - parentLocalSubCom
            );
            Vector3 localCenter = p.ParentLocalCenterOffset - parentLocalSubCom;

            AddConstituentPiece(
                i,
                p.GridPos,
                p.RotY,
                spec,
                mat,
                localPieceXform,
                localCenter,
                p.MassKg,
                p.RelativeMass,
                p.Hp,
                p.CharAmount,
                p.SootAmount,
                p.Wetness,
                p.GlassIntact
            );
            totalMassKg += p.MassKg;
        }

        Mass = Mathf.Max(12f, totalMassKg);
        _remainingCount = _pieces.Count;
        ApplyDominantMaterialPhysics();

        LinearVelocity = initialLinearVel;
        AngularVelocity = initialAngularVel;
        _prevLinearVelocity = LinearVelocity;
        _prevAngularVelocity = AngularVelocity;

        SandboxServices.Instance?.TimeRewind?.RegisterTrackedBody(RewindBodyId, this, "island");
    }

    private void SetupCommonBodyProperties()
    {
        Name = $"CompoundIsland_{RewindBodyId}";
        CollisionLayer = StructuralLayers.CompoundIsland;
        CollisionMask = StructuralLayers.IslandMask;
        ContactMonitor = true;
        MaxContactsReported = 14;
        CanSleep = true;
        AddToGroup("compound_island");
        SetMeta("is_compound_island", true);
    }

    private void ApplyDominantMaterialPhysics()
    {
        float masonryMass = 0f;
        float steelMass = 0f;
        float woodMass = 0f;

        for (int i = 0; i < _pieces.Count; i++)
        {
            var p = _pieces[i];
            if (p.Shattered) continue;
            if (p.MaterialId is "concrete" or "brick") masonryMass += p.MassKg;
            else if (p.MaterialId == "steel") steelMass += p.MassKg;
            else woodMass += p.MassKg;
        }

        float friction;
        float bounce;
        if (masonryMass >= steelMass && masonryMass >= woodMass)
        {
            // Heavy dead-weight concrete/brick masonry: high friction, near-zero bounce, solid settle
            friction = 0.90f;
            bounce = 0.02f;
            LinearDamp = 0.09f;
            AngularDamp = 0.14f;
        }
        else if (steelMass >= woodMass)
        {
            friction = 0.68f;
            bounce = 0.05f;
            LinearDamp = 0.07f;
            AngularDamp = 0.11f;
        }
        else
        {
            friction = 0.72f;
            bounce = 0.08f;
            LinearDamp = 0.05f;
            AngularDamp = 0.09f;
        }

        PhysicsMaterialOverride = new PhysicsMaterial
        {
            Friction = friction,
            Bounce = bounce
        };
    }

    private void AddConstituentPiece(
        int idx,
        GridPos gridPos,
        int rotY,
        PieceSpec spec,
        MaterialSpec mat,
        Transform3D localPieceXform,
        Vector3 localCenterOffset,
        float massKg,
        float relMass,
        float hp,
        float charAmount,
        float sootAmount,
        float wetness,
        bool glassIntact)
    {
        var tmpl = _meshFactory.GetIntactTemplate(spec);

        var meshInst = new MeshInstance3D
        {
            Name = $"PieceMesh_{idx}",
            Mesh = tmpl.MainMesh,
            Transform = localPieceXform * tmpl.MainTransform,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        StructuralMeshFactory.ApplySurfaceMaterials(meshInst, tmpl.MainSurfaceRoles, mat, isGlassPane: false);
        AddChild(meshInst);
        StructuralMeshFactory.ApplyInstanceThermalStress(meshInst, charAmount, sootAmount, wetness, 0f, localTriplanar: true);

        bool pieceHasGlass = (spec.HasGlassPane || tmpl.GlassPaneMesh != null) && tmpl.GlassPaneMesh != null;
        MeshInstance3D? glassInst = null;
        if (pieceHasGlass && glassIntact)
        {
            glassInst = new MeshInstance3D
            {
                Name = $"GlassPane_{idx}",
                Mesh = tmpl.GlassPaneMesh,
                Transform = localPieceXform * tmpl.GlassTransform,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            StructuralMeshFactory.ApplySurfaceMaterials(glassInst, null, mat, isGlassPane: true);
            AddChild(glassInst);
            StructuralMeshFactory.ApplyInstanceThermalStress(glassInst, 0f, sootAmount * 0.5f, wetness, 0f, localTriplanar: true);
        }

        var shapeNode = new CollisionShape3D
        {
            Name = $"PieceShape_{idx}",
            Shape = tmpl.CollisionShape,
            Transform = localPieceXform * tmpl.ShapeTransform
        };
        AddChild(shapeNode);

        float charWeakening = Mathf.Clamp(1.0f - 0.55f * charAmount, 0.25f, 1.0f);

        _pieces.Add(new ConstituentPiece
        {
            GridPos = gridPos,
            BrokenBondMask = 0,
            PieceId = spec.Id,
            MaterialId = mat.Id,
            AudioBankId = mat.AudioBankId,
            RotY = rotY,
            LocalPieceTransform = localPieceXform,
            LocalCenterOffset = localCenterOffset,
            MassKg = massKg,
            RelativeMass = relMass,
            FractureEnergyThreshold = Mathf.Max(4f, mat.FractureEnergyThreshold * charWeakening),
            Hp = hp,
            CharAmount = charAmount,
            SootAmount = sootAmount,
            Wetness = wetness,
            HasGlassPane = pieceHasGlass,
            GlassIntact = pieceHasGlass && glassIntact,
            MainSurfaceRoles = tmpl.MainSurfaceRoles,
            MainMesh = meshInst,
            GlassMesh = glassInst,
            ShapeNode = shapeNode
        });
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (_disposed || Freeze || _remainingCount <= 0) return;
        if (SandboxServices.Instance?.TimeRewind is { IsRewinding: true }) return;

        int contactCount = state.GetContactCount();
        if (contactCount > 0 && _spawnGraceSec <= 0f)
        {
            Transform3D bodyXform = state.Transform;
            // Multi-story dead weight crushes struck lower concrete/brick floors realistically instead of bouncing like toy wood
            float islandWeightScale = Mathf.Clamp(1.0f + Mathf.Sqrt(Mathf.Max(0f, _remainingCount - 1)) * 0.55f, 1.0f, 3.8f);
            float crushRadiusSq = _remainingCount >= 8 ? HeavyContactPieceRadiusSq : ContactPieceRadiusSq;
            float maxEnergyThisTick = 0f;
            float maxSpeedThisTick = 0f;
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

                if (impactSpeed < 2.0f) continue;

                if (impactSpeed > maxSpeedThisTick)
                {
                    maxSpeedThisTick = impactSpeed;
                    maxEnergyPos = contactWorld;
                }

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

                    if (distSq <= crushRadiusSq)
                    {
                        float matCrushFactor = piece.MaterialId is "concrete" or "brick"
                            ? 1.32f
                            : (piece.MaterialId == "wood" ? 1.12f : 0.85f);
                        float kineticEnergy = 0.5f * piece.RelativeMass * impactSpeed * impactSpeed * islandWeightScale * matCrushFactor;
                        if (kineticEnergy > maxEnergyThisTick)
                        {
                            maxEnergyThisTick = kineticEnergy;
                            maxEnergyPos = pieceWorldCenter;
                            loudestBank = piece.AudioBankId;
                        }

                        if (kineticEnergy >= piece.FractureEnergyThreshold)
                        {
                            Vector3 scatter = contactNormal * Mathf.Clamp(impactSpeed * 0.22f, 0.6f, 4.2f);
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
                    float matCrushFactor = piece.MaterialId is "concrete" or "brick"
                        ? 1.32f
                        : (piece.MaterialId == "wood" ? 1.12f : 0.85f);
                    float kineticEnergy = 0.5f * piece.RelativeMass * impactSpeed * impactSpeed * islandWeightScale * matCrushFactor;
                    if (kineticEnergy > maxEnergyThisTick)
                    {
                        maxEnergyThisTick = kineticEnergy;
                        maxEnergyPos = bodyXform * piece.LocalCenterOffset;
                        loudestBank = piece.AudioBankId;
                    }
                    if (kineticEnergy >= piece.FractureEnergyThreshold)
                    {
                        Vector3 scatter = contactNormal * Mathf.Clamp(impactSpeed * 0.22f, 0.6f, 4.2f);
                        _queuedIndices.Add(closestIdx);
                        _pendingShatters.Add(new PendingShatter(closestIdx, scatter));
                        anyShattered = true;
                    }
                }
            }

            if (maxSpeedThisTick >= 2.6f)
            {
                _lastImpactSpeed = Mathf.Max(_lastImpactSpeed, maxSpeedThisTick);
                _lastImpactWorldPos = maxEnergyPos;
                if (_remainingCount >= 2 && (anyShattered || maxSpeedThisTick >= 3.4f))
                {
                    _pendingSplitCheck = true;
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
            _pendingSplitCheck = false;
            _lastImpactSpeed = 0f;

            bool restoredAny = false;
            // Reassemble constituent pieces whose shatter or split timestamp is crossed backwards during rewind!
            for (int i = 0; i < _pieces.Count; i++)
            {
                var piece = _pieces[i];
                piece.BrokenBondMask = 0;
                if (!piece.Shattered) continue;

                piece.AgeSinceShatterSec -= rewindDelta;
                if (piece.AgeSinceShatterSec < 0f)
                {
                    piece.Shattered = false;
                    piece.AgeSinceShatterSec = 0f;
                    _remainingCount++;
                    restoredAny = true;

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

            if (restoredAny)
            {
                RecomputeDynamicCenterOfMass();
            }

            if (_parkedEmptyForRewind && _remainingCount > 0)
            {
                _parkedEmptyForRewind = false;
                _emptyAgeSec = 0f;
            }
            return;
        }

        // Advance shatter/split ages during live play so rewind knows exact elapsed time since each event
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

        // Flush deferred piece shatters & connected-component splits outside _IntegrateForces (100% Jolt-safe!)
        if (_pendingShatters.Count > 0)
        {
            ProcessPendingShatters();
            if (_disposed) return;
        }
        else if (_pendingSplitCheck)
        {
            _pendingSplitCheck = false;
            if (_remainingCount >= 2)
            {
                SnapWeakImpactBondsAndSplit(shatteredNow: 0);
            }
            _lastImpactSpeed = 0f;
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
        _pendingSplitCheck = false;
        _lastImpactSpeed = 0f;

        if (!_parkedEmptyForRewind && _remainingCount > 0 && Visible && !IsVoidParked)
        {
            CollisionLayer = StructuralLayers.CompoundIsland;
            CollisionMask = StructuralLayers.IslandMask;
            RecomputeDynamicCenterOfMass();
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
        _pendingSplitCheck = false;

        if (_remainingCount <= 0)
        {
            ParkEmptyOrDispose();
            return;
        }

        // Immediately split any newly disconnected sub-clusters & snap weak 1-connection joints on impact!
        if (shatteredNow > 0)
        {
            SnapWeakImpactBondsAndSplit(shatteredNow);
        }
        _lastImpactSpeed = 0f;
    }

    /// <summary>
    /// Snaps weak 1-connection limb/neck bonds under heavy impact shock, then runs an exact
    /// 6-neighbor BFS over remaining pieces so separated parts NEVER stay rigidly welded across empty air.
    /// Each separated sub-cluster spawns as its own tilting/falling CompoundIslandBody (or shatters if over budget).
    /// </summary>
    private void SnapWeakImpactBondsAndSplit(int shatteredNow)
    {
        if (_remainingCount <= 1)
        {
            RecomputeDynamicCenterOfMass();
            return;
        }

        var posToIdx = new Dictionary<GridPos, int>(_remainingCount);
        for (int i = 0; i < _pieces.Count; i++)
        {
            if (!_pieces[i].Shattered)
                posToIdx[_pieces[i].GridPos] = i;
        }

        Transform3D bodyXform = GlobalTransform;

        // 1. On hard impact or multi-piece crush, snap weak 1-connection appendages & thin high-shear necks
        // so sticking-out columns, corner walls, and overhanging floor slabs detach & tilt naturally!
        bool heavyImpact = _lastImpactSpeed >= 3.4f || shatteredNow >= 2;
        if (heavyImpact && SplitDepth < 3)
        {
            var deg = new int[_pieces.Count];
            foreach (var kv in posToIdx)
            {
                int idx = kv.Value;
                var p = _pieces[idx];
                int d = 0;
                for (int dir = 0; dir < 6; dir++)
                {
                    if ((p.BrokenBondMask & (1 << dir)) != 0) continue;
                    GridPos nbPos = new(
                        p.GridPos.X + NeighborOffsets[dir].X,
                        p.GridPos.Y + NeighborOffsets[dir].Y,
                        p.GridPos.Z + NeighborOffsets[dir].Z);
                    if (posToIdx.ContainsKey(nbPos)) d++;
                }
                deg[idx] = d;
            }

            float snapRadiusSq = _lastImpactSpeed >= 5.2f ? (7.5f * 7.5f) : (5.2f * 5.2f);
            foreach (var kv in posToIdx)
            {
                int idx = kv.Value;
                var p = _pieces[idx];
                Vector3 pWorld = bodyXform * p.LocalCenterOffset;
                float distToImpactSq = _lastImpactSpeed > 0.1f
                    ? pWorld.DistanceSquaredTo(_lastImpactWorldPos)
                    : 0f;

                // Single-connection appendages (deg == 1) snap free on hard ground slam so they tilt & fall independently
                if (deg[idx] == 1 && (distToImpactSq <= snapRadiusSq || _lastImpactSpeed >= 5.5f || shatteredNow >= 3))
                {
                    for (int dir = 0; dir < 6; dir++)
                    {
                        if ((p.BrokenBondMask & (1 << dir)) != 0) continue;
                        GridPos nbPos = new(
                            p.GridPos.X + NeighborOffsets[dir].X,
                            p.GridPos.Y + NeighborOffsets[dir].Y,
                            p.GridPos.Z + NeighborOffsets[dir].Z);
                        if (posToIdx.TryGetValue(nbPos, out int nbIdx))
                        {
                            // Keep intact only if both pieces are strong steel on a gentle impact
                            bool toughSteel = p.MaterialId == "steel" && _pieces[nbIdx].MaterialId == "steel" && _lastImpactSpeed < 6.5f;
                            if (!toughSteel)
                            {
                                p.BrokenBondMask |= (byte)(1 << dir);
                                _pieces[nbIdx].BrokenBondMask |= (byte)(1 << OppositeDir[dir]);
                            }
                            break;
                        }
                    }
                }
                // On massive multi-story slams, also crack brittle horizontal concrete/brick seams near impact
                else if (_remainingCount >= 10 && _lastImpactSpeed >= 5.6f && distToImpactSq <= 4.2f * 4.2f
                         && p.MaterialId is "concrete" or "brick" && deg[idx] <= 2)
                {
                    for (int dir = 0; dir < 6; dir++)
                    {
                        if (dir == 2 || dir == 3) continue; // keep vertical column stack initially, crack horizontal shear seam
                        if ((p.BrokenBondMask & (1 << dir)) != 0) continue;
                        GridPos nbPos = new(
                            p.GridPos.X + NeighborOffsets[dir].X,
                            p.GridPos.Y + NeighborOffsets[dir].Y,
                            p.GridPos.Z + NeighborOffsets[dir].Z);
                        if (posToIdx.TryGetValue(nbPos, out int nbIdx))
                        {
                            p.BrokenBondMask |= (byte)(1 << dir);
                            _pieces[nbIdx].BrokenBondMask |= (byte)(1 << OppositeDir[dir]);
                        }
                    }
                }
            }
        }

        // 2. Flood-fill remaining pieces into true connected components via intact bonds
        var visited = new bool[_pieces.Count];
        var components = new List<List<int>>(4);
        var queue = new Queue<int>(16);

        foreach (var kv in posToIdx)
        {
            int start = kv.Value;
            if (visited[start]) continue;

            var comp = new List<int>(8);
            visited[start] = true;
            queue.Enqueue(start);

            while (queue.Count > 0)
            {
                int u = queue.Dequeue();
                comp.Add(u);
                var pu = _pieces[u];
                for (int dir = 0; dir < 6; dir++)
                {
                    if ((pu.BrokenBondMask & (1 << dir)) != 0) continue;
                    GridPos nbPos = new(
                        pu.GridPos.X + NeighborOffsets[dir].X,
                        pu.GridPos.Y + NeighborOffsets[dir].Y,
                        pu.GridPos.Z + NeighborOffsets[dir].Z);
                    if (posToIdx.TryGetValue(nbPos, out int v) && !visited[v])
                    {
                        if ((_pieces[v].BrokenBondMask & (1 << OppositeDir[dir])) != 0) continue;
                        visited[v] = true;
                        queue.Enqueue(v);
                    }
                }
            }

            components.Add(comp);
        }

        if (components.Count <= 1)
        {
            RecomputeDynamicCenterOfMass();
            return;
        }

        // Keep the largest component in this parent island; split every smaller separated cluster into its own RigidBody3D!
        int keepIdx = 0;
        for (int c = 1; c < components.Count; c++)
        {
            if (components[c].Count > components[keepIdx].Count)
                keepIdx = c;
        }

        // Compute parent's kept-component local COM so separated chunks get a realistic outward tipping kick
        Vector3 keptComSum = Vector3.Zero;
        float keptMass = 0f;
        var keptComp = components[keepIdx];
        for (int k = 0; k < keptComp.Count; k++)
        {
            var pk = _pieces[keptComp[k]];
            keptComSum += pk.LocalCenterOffset * pk.MassKg;
            keptMass += pk.MassKg;
        }
        Vector3 keptLocalCom = keptMass > 0.01f ? keptComSum / keptMass : Vector3.Zero;
        Vector3 keptWorldCom = bodyXform * keptLocalCom;

        Vector3 curLinVel = LinearVelocity.LengthSquared() > 0.01f ? LinearVelocity : _prevLinearVelocity;
        Vector3 curAngVel = AngularVelocity.LengthSquared() > 0.01f ? AngularVelocity : _prevAngularVelocity;
        IElementalFireEngine? fire = SandboxServices.Instance?.ElementalFire;
        int splitDustPuffs = 0;

        for (int c = 0; c < components.Count; c++)
        {
            if (c == keepIdx) continue;
            var comp = components[c];
            if (comp.Count == 0) continue;

            // Compute exact sub-island COM in parent-local & world space
            Vector3 subComSum = Vector3.Zero;
            float subMass = 0f;
            var transfers = new List<SplitPieceTransfer>(comp.Count);

            for (int k = 0; k < comp.Count; k++)
            {
                int pIdx = comp[k];
                var piece = _pieces[pIdx];
                subComSum += piece.LocalCenterOffset * piece.MassKg;
                subMass += piece.MassKg;

                transfers.Add(new SplitPieceTransfer
                {
                    GridPos = piece.GridPos,
                    RotY = piece.RotY,
                    PieceId = piece.PieceId,
                    MaterialId = piece.MaterialId,
                    ParentLocalPieceTransform = piece.LocalPieceTransform,
                    ParentLocalCenterOffset = piece.LocalCenterOffset,
                    MassKg = piece.MassKg,
                    RelativeMass = piece.RelativeMass,
                    Hp = piece.Hp,
                    CharAmount = piece.CharAmount,
                    SootAmount = piece.SootAmount,
                    Wetness = piece.Wetness,
                    GlassIntact = piece.GlassIntact
                });

                // Mark transferred pieces hidden & disabled on parent (exact rewind parity!)
                piece.Shattered = true;
                piece.AgeSinceShatterSec = 0f;
                piece.HadGlassBeforeShatter = piece.HasGlassPane && piece.GlassIntact;
                _remainingCount--;

                if (GodotObject.IsInstanceValid(piece.MainMesh)) piece.MainMesh.Visible = false;
                if (piece.GlassMesh != null && GodotObject.IsInstanceValid(piece.GlassMesh)) piece.GlassMesh.Visible = false;
                if (GodotObject.IsInstanceValid(piece.ShapeNode)) piece.ShapeNode.Disabled = true;
                Mass = Mathf.Max(8f, Mass - piece.MassKg);
            }

            Vector3 subLocalCom = subMass > 0.01f ? subComSum / subMass : Vector3.Zero;
            Vector3 subWorldCom = bodyXform * subLocalCom;
            Vector3 leverWorld = bodyXform.Basis * (subLocalCom - CenterOfMass);

            // Preserve exact rigid-body momentum at the sub-island COM + gentle outward separation & tilt
            Vector3 away = subWorldCom - keptWorldCom;
            Vector3 awayHoriz = new(away.X, 0f, away.Z);
            Vector3 sepDir = awayHoriz.LengthSquared() > 0.04f ? awayHoriz.Normalized() : Vector3.Right;

            Vector3 childLinVel = curLinVel + curAngVel.Cross(leverWorld) + sepDir * 0.85f;
            Vector3 tiltAxis = Vector3.Up.Cross(sepDir).Normalized();
            Vector3 childAngVel = curAngVel + tiltAxis * Mathf.Clamp(0.55f + _lastImpactSpeed * 0.08f, 0.55f, 1.35f);
            Transform3D childWorldXform = new(bodyXform.Basis, subWorldCom);

            // Crisp localized mineral/sawdust puff right along the snapped seam where the cluster tears away
            if (fire != null && splitDustPuffs < 3)
            {
                var seamMat = _catalog.GetMaterial(transfers[0].MaterialId);
                float dScale = StructuralMeshFactory.GetMaterialDustIntensityScale(seamMat);
                if (dScale > 0.15f)
                {
                    Vector3 seamMid = keptWorldCom.Lerp(subWorldCom, 0.52f);
                    fire.SpawnDustPlume(
                        seamMid,
                        radius: Mathf.Clamp(1.35f + transfers.Count * 0.14f, 1.35f, 2.5f),
                        intensity: Mathf.Clamp(0.52f * dScale, 0.25f, 0.85f),
                        StructuralMeshFactory.GetMaterialDustTint(seamMat)
                    );
                    splitDustPuffs++;
                }
            }

            var spawned = SpawnSplitSubIsland?.Invoke(this, transfers, childWorldXform, childLinVel, childAngVel);
            if (spawned == null)
            {
                // Budget fallback: shatter the separated pieces cleanly into Voronoi shards instead of leaving them glued!
                for (int k = 0; k < transfers.Count; k++)
                {
                    var tr = transfers[k];
                    var spec = _catalog.GetPiece(tr.PieceId);
                    var mat = _catalog.GetMaterial(tr.MaterialId);
                    _fracturePool.SpawnPieceFracture(
                        spec,
                        mat,
                        bodyXform * tr.ParentLocalPieceTransform,
                        childLinVel,
                        childAngVel,
                        sepDir * 2.0f,
                        tr.CharAmount,
                        tr.SootAmount,
                        tr.Wetness
                    );
                }
            }
        }

        if (_remainingCount <= 0)
        {
            ParkEmptyOrDispose();
            return;
        }

        RecomputeDynamicCenterOfMass();
        ApplyDominantMaterialPhysics();
        Sleeping = false;
    }

    private void RecomputeDynamicCenterOfMass()
    {
        Vector3 weightedSum = Vector3.Zero;
        float totalMass = 0f;
        for (int i = 0; i < _pieces.Count; i++)
        {
            var p = _pieces[i];
            if (p.Shattered) continue;
            weightedSum += p.LocalCenterOffset * p.MassKg;
            totalMass += p.MassKg;
        }

        if (totalMass > 0.01f)
        {
            CenterOfMassMode = CenterOfMassModeEnum.Custom;
            CenterOfMass = weightedSum / totalMass;
            Mass = Mathf.Max(10f, totalMass);
        }
    }

    private void ParkEmptyOrDispose()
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
            _lastImpactWorldPos = blastPos;
            _lastImpactSpeed = Mathf.Max(_lastImpactSpeed, 5.8f);
            if (_remainingCount >= 2)
                _pendingSplitCheck = true;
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
