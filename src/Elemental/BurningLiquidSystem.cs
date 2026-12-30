using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using Godot;
using SysVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Elemental;

/// <summary>
/// Real-time 60 FPS GPU-instanced physical burning liquid fuel system for Molotov Cocktails.
/// Simulates cohesive splashed gasoline droplets, wall-clinging gravity drips, horizontal flow
/// across floors/roofs/second-story slabs/ledges, and over-edge liquid pouring onto lower
/// surfaces against the exact 0.125m micro-voxel world + baseplate.
/// </summary>
public sealed partial class BurningLiquidSystem : Node3D
{
    private const int Capacity = 512;
    private const float MaxSubstepSec = 1.0f / 60.0f;
    private const float GravityMps2 = 14.2f;
    private const float WallGravityMps2 = 4.6f;
    private const float MaxWallDripSpeed = 2.85f;
    private const float VoxelStepMeters = 0.125f;
    private const string LiquidShaderPath = "res://assets/shaders/burning_liquid.gdshader";

    private enum LiquidMode : byte
    {
        Airborne = 0,
        WallDrip = 1,
        SurfaceFlow = 2
    }

    private struct LiquidBlob
    {
        public bool Active;
        public LiquidMode Mode;
        public Vector3 Position;
        public Vector3 Velocity;
        public Vector3 SurfaceNormal;
        public Vector3 FlowOrigin;
        public float BaseRadius;
        public float Age;
        public float Lifetime;
        public float SpawnSimTime;
        public float Heat;
        public float Seed;
        public float SurfaceAge;
        public bool SeededSurfaceSlick;
    }

    public readonly record struct SurfaceSlickDeposit(
        Vector3 WorldPos,
        Vector3 SurfaceNormal,
        float InitialRadius,
        float TargetRadius,
        float SpreadDurationSec,
        float DurationSec
    );

    private readonly LiquidBlob[] _blobs = new LiquidBlob[Capacity];
    private readonly Random _rng = new(4711);
    private readonly List<SurfaceSlickDeposit> _pendingDeposits = new(16);
    private readonly List<Vector3> _voxelIgnitePoints = new(24);
    private int _writeCursor;
    private int _activeCount;
    private int _pyroEmitCursor;
    private float _voxelIgniteAccum;

    private MultiMeshInstance3D _mmi = null!;
    private MultiMesh _mm = null!;

    public int ActiveCount => _activeCount;

    public override void _Ready()
    {
        Name = "BurningLiquidSystem";
        BuildMultiMesh();
    }

    private void BuildMultiMesh()
    {
        Material mat;
        if (ResourceLoader.Exists(LiquidShaderPath))
        {
            mat = new ShaderMaterial
            {
                Shader = GD.Load<Shader>(LiquidShaderPath),
                RenderPriority = 1
            };
        }
        else
        {
            mat = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.28f, 0.12f, 0.03f, 0.92f),
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                Roughness = 0.08f,
                Metallic = 0.12f,
                EmissionEnabled = true,
                Emission = new Color(1.0f, 0.44f, 0.06f),
                EmissionEnergyMultiplier = 2.6f,
                VertexColorUseAsAlbedo = true
            };
        }

        var sphere = new SphereMesh
        {
            Radius = 0.5f,
            Height = 1.0f,
            RadialSegments = 10,
            Rings = 6,
            Material = mat
        };

        _mm = new MultiMesh
        {
            Mesh = sphere,
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            InstanceCount = Capacity,
            VisibleInstanceCount = 0
        };

        _mmi = new MultiMeshInstance3D
        {
            Name = "BurningLiquidMultiMesh",
            Multimesh = _mm,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            ExtraCullMargin = 200.0f,
            Visible = false
        };
        AddChild(_mmi);
    }

    public void ClearAll()
    {
        for (int i = 0; i < Capacity; i++)
            _blobs[i].Active = false;
        _activeCount = 0;
        _pendingDeposits.Clear();
        _voxelIgnitePoints.Clear();
        if (_mm != null)
            _mm.VisibleInstanceCount = 0;
        if (_mmi != null)
            _mmi.Visible = false;
    }

    public void ClearSphere(Vector3 center, float radius)
    {
        float rSq = radius * radius;
        for (int i = 0; i < Capacity; i++)
        {
            if (_blobs[i].Active && _blobs[i].Position.DistanceSquaredTo(center) <= rSq)
                _blobs[i].Active = false;
        }
    }

    public void CoolInSphere(Vector3 center, float radius, float coolingStrength)
    {
        float rSq = radius * radius;
        for (int i = 0; i < Capacity; i++)
        {
            if (!_blobs[i].Active) continue;
            float dSq = _blobs[i].Position.DistanceSquaredTo(center);
            if (dSq > rSq) continue;
            float falloff = Math.Clamp(1.0f - MathF.Sqrt(dSq) / MathF.Max(0.05f, radius), 0.25f, 1.0f);
            _blobs[i].Heat = MathF.Max(0f, _blobs[i].Heat - coolingStrength * falloff * 0.45f);
            _blobs[i].Lifetime = MathF.Max(_blobs[i].Age + 0.15f, _blobs[i].Lifetime - coolingStrength * falloff * 2.2f);
        }
    }

    /// <summary>
    /// Unleashes a realistic liquid gasoline splash right at <paramref name="impactPos"/> oriented
    /// to <paramref name="impactNormal"/> and inheriting momentum from <paramref name="impactVelocity"/>.
    /// Produces both immediate surface-clinging flow/drips and arcing airborne splash streams that
    /// coat any struck walls, roofs, second-floor slabs, ledges, or ground.
    /// </summary>
    public void SpawnMolotovLiquidSplash(
        Vector3 impactPos,
        Vector3 impactNormal,
        Vector3 impactVelocity,
        float simTime,
        int blobCount = 56)
    {
        if (_mm == null) return;

        Vector3 n = impactNormal.LengthSquared() > 1e-4f ? impactNormal.Normalized() : Vector3.Up;
        Basis surfBasis = BuildBasisFromNormal(n);
        Vector3 tanX = surfBasis.X;
        Vector3 tanZ = surfBasis.Z;

        // Tangent component of incoming throw velocity makes the splash fan realistically in the throw direction
        Vector3 incomingTan = impactVelocity - n * impactVelocity.Dot(n);
        float tanSpeed = incomingTan.Length();
        if (tanSpeed > 6.5f)
            incomingTan = incomingTan * (6.5f / tanSpeed);

        bool isVerticalHit = MathF.Abs(n.Y) < 0.55f;
        int clamped = Math.Clamp(blobCount, 18, 96);

        for (int i = 0; i < clamped; i++)
        {
            float angle = (i / (float)clamped) * MathF.Tau + ((float)_rng.NextDouble() - 0.5f) * 0.35f;
            float r1 = (float)_rng.NextDouble();
            float r2 = (float)_rng.NextDouble();
            float r3 = (float)_rng.NextDouble();

            Vector3 radialTan = (tanX * MathF.Cos(angle) + tanZ * MathF.Sin(angle)).Normalized();

            // 32% cling immediately right where you threw it (smooth instant surface flow or wall drip)
            // 68% arc outward in a splash fan and coat surrounding surfaces / lower ledges / ground!
            bool instantCling = i < clamped / 3;

            Vector3 spawnPos = impactPos + n * (0.045f + 0.03f * r1) + radialTan * (0.06f + 0.14f * r2);
            if (spawnPos.Y < 0.035f)
                spawnPos.Y = 0.035f;

            LiquidMode mode;
            Vector3 vel;
            float baseRadius;
            float lifetime;

            if (instantCling)
            {
                if (isVerticalHit)
                {
                    mode = LiquidMode.WallDrip;
                    Vector3 horizTan = radialTan;
                    horizTan.Y = 0f;
                    if (horizTan.LengthSquared() > 1e-4f)
                        horizTan = horizTan.Normalized();
                    vel = horizTan * (0.55f + 1.35f * r1) + new Vector3(0f, -(0.45f + 1.25f * r2) + MathF.Min(0.75f, incomingTan.Y * 0.25f), 0f);
                }
                else
                {
                    mode = LiquidMode.SurfaceFlow;
                    vel = radialTan * (1.25f + 2.15f * r1) + incomingTan * 0.22f;
                    vel.Y = 0f;
                }
                baseRadius = 0.078f + 0.052f * r3;
                lifetime = 7.2f + 4.4f * r2;
            }
            else
            {
                mode = LiquidMode.Airborne;
                float outSpeed = 1.65f + 3.65f * r1;
                float rebound = isVerticalHit ? (0.85f + 1.85f * r2) : (1.55f + 2.85f * r2);
                vel = radialTan * outSpeed
                    + n * rebound
                    + Vector3.Up * (isVerticalHit ? (0.55f + 1.65f * r3) : (0.35f + 1.15f * r3))
                    + incomingTan * (0.28f + 0.18f * r2);
                baseRadius = 0.064f + 0.048f * r3;
                lifetime = 6.6f + 4.8f * r2;
            }

            _blobs[_writeCursor] = new LiquidBlob
            {
                Active = true,
                Mode = mode,
                Position = spawnPos,
                Velocity = vel,
                SurfaceNormal = n,
                FlowOrigin = impactPos,
                BaseRadius = baseRadius,
                Age = 0f,
                Lifetime = lifetime,
                SpawnSimTime = simTime,
                Heat = 0.52f + 0.28f * r1, // Starts compact & warms smoothly as the liquid spreads
                Seed = (float)_rng.NextDouble(),
                SurfaceAge = 0f,
                SeededSurfaceSlick = instantCling // Impact point itself already receives the primary slick
            };
            _writeCursor = (_writeCursor + 1) % Capacity;
        }
    }

    public void Tick(
        float dt,
        float simTime,
        IVoxelSandboxEngine? voxel,
        PyroVolumeCore? pyro,
        SysVec3 windVec,
        bool isRewinding,
        List<SurfaceSlickDeposit> outDeposits,
        List<Vector3> outIgnitePoints)
    {
        outDeposits.Clear();
        outIgnitePoints.Clear();

        if (_mm == null || _mmi == null)
            return;

        if (isRewinding)
        {
            RenderRewinding(simTime);
            return;
        }

        float clampedDt = Math.Clamp(dt, 0f, 0.10f);
        int substeps = Math.Clamp((int)MathF.Ceiling(clampedDt / MaxSubstepSec), 1, 4);
        float subDt = clampedDt / substeps;

        _pendingDeposits.Clear();
        _voxelIgnitePoints.Clear();

        for (int s = 0; s < substeps; s++)
        {
            StepLiquidPhysics(subDt, voxel);
        }

        // Flush newly discovered secondary surface pools (e.g. liquid dripping down a wall or pouring off a roof!)
        for (int i = 0; i < _pendingDeposits.Count; i++)
            outDeposits.Add(_pendingDeposits[i]);

        // Smoothly feed volumetric fire & voxel ignition from active spreading liquid
        if (pyro != null && _activeCount > 0)
            FeedLiquidFireIntoPyro(clampedDt, simTime, pyro, windVec);

        _voxelIgniteAccum += clampedDt;
        if (_voxelIgniteAccum >= 0.18f)
        {
            _voxelIgniteAccum = 0f;
            CollectVoxelIgnitePoints(outIgnitePoints);
        }

        UploadMultiMesh();
    }

    private void StepLiquidPhysics(float dt, IVoxelSandboxEngine? voxel)
    {
        float airDrag = MathF.Exp(-0.85f * dt);
        float floorDrag = MathF.Exp(-2.35f * dt);
        float wallLatDrag = MathF.Exp(-4.2f * dt);

        int alive = 0;
        for (int i = 0; i < Capacity; i++)
        {
            if (!_blobs[i].Active)
                continue;

            ref LiquidBlob b = ref _blobs[i];
            b.Age += dt;
            if (b.Age >= b.Lifetime || b.Position.Y < -18f)
            {
                b.Active = false;
                continue;
            }

            // Smoothly ramp heat from small initial ignition (0.52) -> full glowing burning fuel (1.0) over ~1.8s
            float rampTarget = b.Age < b.Lifetime * 0.72f ? 1.0f : Math.Clamp((b.Lifetime - b.Age) / (b.Lifetime * 0.28f), 0f, 1f);
            b.Heat += (rampTarget - b.Heat) * Math.Clamp(dt * 1.45f, 0f, 1f);

            switch (b.Mode)
            {
                case LiquidMode.Airborne:
                    StepAirborne(ref b, dt, airDrag, voxel);
                    break;
                case LiquidMode.WallDrip:
                    StepWallDrip(ref b, dt, wallLatDrag, voxel);
                    break;
                case LiquidMode.SurfaceFlow:
                    StepSurfaceFlow(ref b, dt, floorDrag, voxel);
                    break;
            }

            alive++;
        }

        _activeCount = alive;
    }

    private void StepAirborne(ref LiquidBlob b, float dt, float airDrag, IVoxelSandboxEngine? voxel)
    {
        Vector3 prevPos = b.Position;
        b.Velocity *= airDrag;
        b.Velocity.Y -= GravityMps2 * dt;
        Vector3 nextPos = prevPos + b.Velocity * dt;

        // 1. Baseplate ground landing
        if (nextPos.Y <= 0.032f)
        {
            nextPos.Y = 0.032f;
            b.Position = nextPos;
            b.SurfaceNormal = Vector3.Up;
            b.Mode = LiquidMode.SurfaceFlow;
            b.SurfaceAge = 0f;
            b.FlowOrigin = nextPos;

            Vector3 horiz = new Vector3(b.Velocity.X, 0f, b.Velocity.Z);
            float hSpd = horiz.Length();
            if (hSpd < 0.45f)
            {
                float ang = b.Seed * MathF.Tau;
                horiz = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang)) * (0.95f + b.Seed * 1.15f);
            }
            else
            {
                horiz *= 0.62f;
            }
            b.Velocity = horiz;
            TryQueueDeposit(ref b, nextPos, Vector3.Up, voxel);
            return;
        }

        // 2. Exact 0.125m micro-voxel surface collision (walls, roofs, 2nd-floor slabs, stairs, rubble)
        if (voxel != null && voxel.IsStaticVoxelSolidAt(nextPos))
        {
            Vector3 normal = EstimateVoxelSurfaceNormal(prevPos, nextPos, voxel);
            Vector3 surfPos = ResolveSurfacePoint(prevPos, nextPos, normal, voxel);
            b.Position = surfPos;
            b.SurfaceNormal = normal;
            b.SurfaceAge = 0f;
            b.FlowOrigin = surfPos;

            if (normal.Y >= 0.58f)
            {
                // Landed on top of a roof, 2nd-floor deck, porch, or ledge -> spread horizontally across that surface!
                b.Mode = LiquidMode.SurfaceFlow;
                Vector3 tang = b.Velocity - normal * b.Velocity.Dot(normal);
                tang.Y = 0f;
                if (tang.LengthSquared() < 0.20f)
                {
                    float ang = b.Seed * MathF.Tau;
                    tang = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang)) * (0.95f + b.Seed * 1.1f);
                }
                else
                {
                    tang *= 0.64f;
                }
                b.Velocity = tang;
                TryQueueDeposit(ref b, surfPos, Vector3.Up, voxel);
            }
            else if (normal.Y <= -0.58f)
            {
                // Splashed against an underside/ceiling -> deflect downward cleanly
                b.Velocity.Y = -MathF.Abs(b.Velocity.Y) * 0.35f - 0.6f;
                b.Velocity.X *= 0.55f;
                b.Velocity.Z *= 0.55f;
            }
            else
            {
                // Struck a vertical wall face -> cling & smoothly drip down the wall!
                b.Mode = LiquidMode.WallDrip;
                Vector3 tang = b.Velocity - normal * b.Velocity.Dot(normal);
                b.Velocity = new Vector3(
                    tang.X * 0.35f,
                    Math.Clamp(tang.Y * 0.28f - 0.55f, -MaxWallDripSpeed, 0.45f),
                    tang.Z * 0.35f);
                TryQueueDeposit(ref b, surfPos, normal, voxel);
            }
            return;
        }

        b.Position = nextPos;
    }

    private void StepWallDrip(ref LiquidBlob b, float dt, float wallLatDrag, IVoxelSandboxEngine? voxel)
    {
        b.SurfaceAge += dt;

        // Viscous downward flow clinging to the wall face
        b.Velocity.X *= wallLatDrag;
        b.Velocity.Z *= wallLatDrag;
        b.Velocity.Y = MathF.Max(-MaxWallDripSpeed, b.Velocity.Y - WallGravityMps2 * dt);

        // Keep velocity tangent to the wall normal
        b.Velocity -= b.SurfaceNormal * b.Velocity.Dot(b.SurfaceNormal);
        Vector3 nextPos = b.Position + b.Velocity * dt;

        // Check if liquid reached the baseplate floor
        if (nextPos.Y <= 0.036f)
        {
            nextPos.Y = 0.036f;
            b.Position = nextPos + b.SurfaceNormal * 0.06f;
            b.SurfaceNormal = Vector3.Up;
            b.Mode = LiquidMode.SurfaceFlow;
            b.SurfaceAge = 0f;
            b.FlowOrigin = b.Position;
            float sideAng = (b.Seed - 0.5f) * 1.4f;
            Vector3 outDir = new Vector3(b.SurfaceNormal.X, 0f, b.SurfaceNormal.Z);
            // Push gently away from wall along ground
            Basis basis = BuildBasisFromNormal(Vector3.Up);
            Vector3 spread = (outDir.LengthSquared() > 1e-4f ? outDir.Normalized() : basis.X).Rotated(Vector3.Up, sideAng);
            b.Velocity = spread * (1.15f + 0.95f * b.Seed);
            b.SeededSurfaceSlick = false;
            TryQueueDeposit(ref b, b.Position, Vector3.Up, voxel);
            return;
        }

        // Check if liquid dripped onto a ledge, porch, window sill, or lower floor slab
        if (voxel != null && voxel.IsStaticVoxelSolidAt(nextPos - new Vector3(0f, 0.07f, 0f)))
        {
            Vector3 ledgePos = new Vector3(nextPos.X, nextPos.Y + 0.02f, nextPos.Z) + b.SurfaceNormal * 0.05f;
            b.Position = ledgePos;
            b.SurfaceNormal = Vector3.Up;
            b.Mode = LiquidMode.SurfaceFlow;
            b.SurfaceAge = 0f;
            b.FlowOrigin = ledgePos;
            float spreadAng = b.Seed * MathF.Tau;
            b.Velocity = new Vector3(MathF.Cos(spreadAng), 0f, MathF.Sin(spreadAng)) * (0.95f + 0.85f * b.Seed);
            b.SeededSurfaceSlick = false;
            TryQueueDeposit(ref b, ledgePos, Vector3.Up, voxel);
            return;
        }

        // Check if wall behind the dripping fuel vanished (e.g., glass shattered or wood burned through!)
        if (voxel != null && !voxel.IsStaticVoxelSolidAt(nextPos - b.SurfaceNormal * 0.16f))
        {
            b.Position = nextPos;
            b.Mode = LiquidMode.Airborne;
            return;
        }

        b.Position = nextPos;
    }

    private void StepSurfaceFlow(ref LiquidBlob b, float dt, float floorDrag, IVoxelSandboxEngine? voxel)
    {
        b.SurfaceAge += dt;

        // Smooth viscous outward liquid creep during the first 2.6s on a surface
        b.Velocity.Y = 0f;
        b.Velocity *= floorDrag;
        if (b.SurfaceAge < 2.6f)
        {
            Vector3 outFromOrigin = b.Position - b.FlowOrigin;
            outFromOrigin.Y = 0f;
            float d = outFromOrigin.Length();
            if (d > 0.02f && d < 2.35f)
            {
                float creepPush = (1.0f - b.SurfaceAge / 2.6f) * 1.15f;
                b.Velocity += (outFromOrigin / d) * (creepPush * dt);
            }
        }

        Vector3 nextPos = b.Position + b.Velocity * dt;

        // Deflect cleanly around vertical walls sitting on this floor/deck (never clip into solid walls!)
        if (voxel != null && voxel.IsStaticVoxelSolidAt(nextPos + new Vector3(0f, 0.075f, 0f)))
        {
            Vector3 wallN = EstimateVoxelSurfaceNormal(b.Position + new Vector3(0f, 0.075f, 0f), nextPos + new Vector3(0f, 0.075f, 0f), voxel);
            wallN.Y = 0f;
            if (wallN.LengthSquared() > 1e-4f)
            {
                wallN = wallN.Normalized();
                b.Velocity -= wallN * b.Velocity.Dot(wallN);
                b.Velocity *= 0.72f;
                nextPos = b.Position + b.Velocity * dt;
            }
            else
            {
                b.Velocity *= -0.25f;
                nextPos = b.Position;
            }
        }

        // Real liquid over-edge pouring! If flowing on an elevated roof, 2nd floor, or ledge and
        // the floor beneath disappears, pour smoothly over the edge under gravity!
        if (nextPos.Y > 0.09f && voxel != null)
        {
            bool supported =
                voxel.IsStaticVoxelSolidAt(nextPos - new Vector3(0f, 0.11f, 0f)) ||
                voxel.IsStaticVoxelSolidAt(nextPos - new Vector3(0f, 0.19f, 0f));
            if (!supported)
            {
                b.Position = nextPos;
                b.Mode = LiquidMode.Airborne;
                b.Velocity.Y = -0.55f;
                b.SeededSurfaceSlick = false;
                return;
            }
        }

        b.Position = nextPos;
    }

    private void TryQueueDeposit(ref LiquidBlob b, Vector3 pos, Vector3 normal, IVoxelSandboxEngine? voxel)
    {
        if (b.SeededSurfaceSlick || _pendingDeposits.Count >= 6)
            return;

        // Deduplicate deposits queued on the same tick within 0.55m
        for (int i = 0; i < _pendingDeposits.Count; i++)
        {
            if (_pendingDeposits[i].WorldPos.DistanceSquaredTo(pos) < 0.55f * 0.55f &&
                _pendingDeposits[i].SurfaceNormal.Dot(normal) > 0.75f)
            {
                b.SeededSurfaceSlick = true;
                return;
            }
        }

        b.SeededSurfaceSlick = true;
        bool isWall = MathF.Abs(normal.Y) < 0.55f;
        float targetRad = isWall ? 1.05f : MeasureSupportedSurfaceRadius(pos, 2.05f, voxel);
        float initRad = MathF.Min(isWall ? 0.30f : 0.38f, targetRad * 0.65f);
        _pendingDeposits.Add(new SurfaceSlickDeposit(
            WorldPos: pos,
            SurfaceNormal: normal,
            InitialRadius: initRad,
            TargetRadius: targetRad,
            SpreadDurationSec: isWall ? 2.1f : 2.8f,
            DurationSec: 14.5f
        ));
    }

    /// <summary>
    /// Measures how far solid horizontal support extends from <paramref name="pos"/> along ±X/±Z so elevated
    /// roof/canopy/2nd-floor oil slicks hug the real structure and never overhang into mid-air!
    /// </summary>
    public static float MeasureSupportedSurfaceRadius(Vector3 pos, float desiredRadius, IVoxelSandboxEngine? voxel)
    {
        if (pos.Y <= 0.25f || voxel == null)
            return desiredRadius;

        float minSpan = desiredRadius;
        Vector3[] dirs = [Vector3.Right, Vector3.Left, Vector3.Back, Vector3.Forward];
        for (int d = 0; d < dirs.Length; d++)
        {
            float reach = 0.28f;
            for (float dist = 0.25f; dist <= desiredRadius; dist += 0.25f)
            {
                Vector3 probe = pos + dirs[d] * dist - new Vector3(0f, 0.14f, 0f);
                if (voxel.IsStaticVoxelSolidAt(probe))
                    reach = dist;
                else
                    break;
            }
            if (reach < minSpan)
                minSpan = reach;
        }
        return Math.Clamp(minSpan + 0.12f, 0.42f, desiredRadius);
    }

    private static Vector3 EstimateVoxelSurfaceNormal(Vector3 prevPos, Vector3 solidPos, IVoxelSandboxEngine voxel)
    {
        Vector3 n = Vector3.Zero;
        if (!voxel.IsStaticVoxelSolidAt(solidPos + new Vector3(VoxelStepMeters, 0f, 0f))) n.X += 1f;
        if (!voxel.IsStaticVoxelSolidAt(solidPos - new Vector3(VoxelStepMeters, 0f, 0f))) n.X -= 1f;
        if (!voxel.IsStaticVoxelSolidAt(solidPos + new Vector3(0f, VoxelStepMeters, 0f))) n.Y += 1f;
        if (!voxel.IsStaticVoxelSolidAt(solidPos - new Vector3(0f, VoxelStepMeters, 0f))) n.Y -= 1f;
        if (!voxel.IsStaticVoxelSolidAt(solidPos + new Vector3(0f, 0f, VoxelStepMeters))) n.Z += 1f;
        if (!voxel.IsStaticVoxelSolidAt(solidPos - new Vector3(0f, 0f, VoxelStepMeters))) n.Z -= 1f;

        if (n.LengthSquared() > 1e-4f)
            return n.Normalized();

        Vector3 back = prevPos - solidPos;
        if (back.LengthSquared() > 1e-6f)
        {
            float ax = MathF.Abs(back.X);
            float ay = MathF.Abs(back.Y);
            float az = MathF.Abs(back.Z);
            if (ay >= ax && ay >= az) return back.Y >= 0f ? Vector3.Up : Vector3.Down;
            if (ax >= az) return back.X >= 0f ? Vector3.Right : Vector3.Left;
            return back.Z >= 0f ? Vector3.Back : Vector3.Forward;
        }

        return Vector3.Up;
    }

    private static Vector3 ResolveSurfacePoint(Vector3 prevPos, Vector3 solidPos, Vector3 normal, IVoxelSandboxEngine voxel)
    {
        // Step halfway back from solidPos toward prevPos, then push slightly outside the solid voxel face
        Vector3 pt = prevPos.Lerp(solidPos, 0.45f);
        for (int step = 0; step < 3; step++)
        {
            if (!voxel.IsStaticVoxelSolidAt(pt))
                break;
            pt += normal * (VoxelStepMeters * 0.55f);
        }
        return pt + normal * 0.025f;
    }

    private void FeedLiquidFireIntoPyro(float dt, float simTime, PyroVolumeCore pyro, SysVec3 windVec)
    {
        // Sample up to 14 active liquid blobs per frame in round-robin so fire follows the actual liquid smoothly
        int samplesBudget = Math.Min(14, _activeCount);
        int checkedCount = 0;
        int emitted = 0;

        while (emitted < samplesBudget && checkedCount < Capacity)
        {
            int idx = _pyroEmitCursor;
            _pyroEmitCursor = (_pyroEmitCursor + 1) % Capacity;
            checkedCount++;

            ref readonly LiquidBlob b = ref _blobs[idx];
            if (!b.Active || b.Heat <= 0.14f)
                continue;

            float colRad = b.Mode == LiquidMode.Airborne ? 0.32f : Math.Clamp(0.36f + b.SurfaceAge * 0.12f, 0.36f, 0.62f);
            float colH = b.Mode == LiquidMode.Airborne
                ? 0.75f
                : Math.Clamp(0.95f + b.Heat * 0.85f + MathF.Min(0.65f, b.SurfaceAge * 0.22f), 0.95f, 2.35f);

            pyro.InjectBurningColumn(
                new SysVec3(b.Position.X, b.Position.Y + 0.08f, b.Position.Z),
                baseRadius: colRad,
                columnHeight: colH,
                tempPeak: 2.15f + b.Heat * 0.45f,
                fuelRate: 0.58f * b.Heat,
                smokeRate: (emitted % 3 == 0) ? (0.48f * b.Heat) : 0f,
                upwardVel: 4.2f + b.Heat * 2.2f,
                windVec,
                dt: Math.Clamp(dt * 1.4f, 0.02f, 0.09f),
                jitterPhase: simTime + b.Seed * 7.3f,
                injectFlames: true,
                injectSmoke: (emitted % 3 == 0));

            emitted++;
        }
    }

    private void CollectVoxelIgnitePoints(List<Vector3> outPoints)
    {
        for (int i = 0; i < Capacity && outPoints.Count < 16; i++)
        {
            ref readonly LiquidBlob b = ref _blobs[i];
            if (!b.Active || b.Heat < 0.25f || b.Mode == LiquidMode.Airborne)
                continue;

            bool tooClose = false;
            for (int j = 0; j < outPoints.Count; j++)
            {
                if (outPoints[j].DistanceSquaredTo(b.Position) < 0.65f * 0.65f)
                {
                    tooClose = true;
                    break;
                }
            }
            if (!tooClose)
                outPoints.Add(b.Position);
        }
    }

    private void RenderRewinding(float simTime)
    {
        int visibleIdx = 0;
        for (int i = 0; i < Capacity; i++)
        {
            if (!_blobs[i].Active) continue;
            ref LiquidBlob b = ref _blobs[i];
            if (simTime < b.SpawnSimTime)
            {
                b.Active = false;
                continue;
            }
            WriteBlobInstance(ref b, visibleIdx++);
        }
        _activeCount = visibleIdx;
        _mm.VisibleInstanceCount = visibleIdx;
        _mmi.Visible = visibleIdx > 0;
    }

    private void UploadMultiMesh()
    {
        int visibleIdx = 0;
        for (int i = 0; i < Capacity; i++)
        {
            if (!_blobs[i].Active) continue;
            WriteBlobInstance(ref _blobs[i], visibleIdx++);
        }
        _mm.VisibleInstanceCount = visibleIdx;
        _mmi.Visible = visibleIdx > 0;
    }

    private void WriteBlobInstance(ref LiquidBlob b, int instanceIdx)
    {
        float lifeFrac = Math.Clamp(b.Age / MathF.Max(0.05f, b.Lifetime), 0f, 1f);
        float alpha = lifeFrac > 0.72f ? Math.Clamp((1.0f - lifeFrac) / 0.28f, 0f, 1f) : 0.88f;

        // Once settled onto a floor/roof for > 2.0s, smoothly blend droplets into the underlying continuous fuel slick!
        if (b.Mode == LiquidMode.SurfaceFlow && b.SurfaceAge > 1.8f)
        {
            float settleFade = Math.Clamp(1.0f - (b.SurfaceAge - 1.8f) / 1.8f, 0.12f, 1.0f);
            alpha *= settleFade;
        }

        float r = b.BaseRadius * 0.78f * (lifeFrac > 0.78f ? (0.45f + 0.55f * alpha) : 1.0f);

        Basis basis;
        if (b.Mode == LiquidMode.Airborne)
        {
            float spd = b.Velocity.Length();
            Vector3 dir = spd > 0.1f ? b.Velocity / spd : Vector3.Down;
            basis = BuildBasisFromNormal(dir);
            float stretch = Math.Clamp(1.85f + spd * 0.34f, 1.85f, 5.2f);
            basis = basis.Scaled(new Vector3(r * 0.56f, r * stretch, r * 0.56f));
        }
        else if (b.Mode == LiquidMode.WallDrip)
        {
            // Slender glossy liquid rivulets running straight down vertical walls!
            Vector3 n = b.SurfaceNormal.LengthSquared() > 1e-4f ? b.SurfaceNormal.Normalized() : Vector3.Back;
            Vector3 downDir = (Vector3.Down - n * Vector3.Down.Dot(n));
            if (downDir.LengthSquared() < 1e-4f) downDir = Vector3.Down;
            else downDir = downDir.Normalized();
            Vector3 side = downDir.Cross(n).Normalized();
            basis = new Basis(side, n, downDir);
            float dripLen = Math.Clamp(2.6f + MathF.Abs(b.Velocity.Y) * 0.85f + MathF.Min(1.5f, b.SurfaceAge * 0.55f), 2.6f, 5.6f);
            basis = basis.Scaled(new Vector3(r * 0.92f, 0.024f, r * dripLen));
        }
        else
        {
            // Sleek thin wet gasoline streaks gliding across floors, roofs, or 2nd-floor decks
            Vector3 n = b.SurfaceNormal.LengthSquared() > 1e-4f ? b.SurfaceNormal.Normalized() : Vector3.Up;
            Vector3 flowDir = b.Velocity;
            flowDir.Y = 0f;
            float fSpd = flowDir.Length();
            Vector3 fwd = fSpd > 0.05f ? flowDir / fSpd : new Vector3(MathF.Cos(b.Seed * MathF.Tau), 0f, MathF.Sin(b.Seed * MathF.Tau));
            Vector3 side = n.Cross(fwd).Normalized();
            basis = new Basis(side, n, fwd);
            float spreadGrow = Math.Clamp(1.05f + MathF.Min(0.75f, b.SurfaceAge * 0.35f), 1.05f, 1.80f);
            float stretch = Math.Clamp(1.20f + fSpd * 0.45f, 1.20f, 2.5f);
            basis = basis.Scaled(new Vector3(r * spreadGrow * 1.05f, 0.024f, r * spreadGrow * 1.15f * stretch));
        }

        _mm.SetInstanceTransform(instanceIdx, new Transform3D(basis, b.Position));
        _mm.SetInstanceColor(instanceIdx, new Color(1.0f, 0.92f, 0.84f, alpha));
        _mm.SetInstanceCustomData(instanceIdx, new Color(b.Heat, b.Seed, (float)b.Mode * 0.5f, 1.0f));
    }

    private static Basis BuildBasisFromNormal(Vector3 upNormal)
    {
        Vector3 up = upNormal.LengthSquared() > 1e-6f ? upNormal.Normalized() : Vector3.Up;
        Vector3 refAxis = MathF.Abs(up.Y) < 0.95f ? Vector3.Up : Vector3.Right;
        Vector3 x = refAxis.Cross(up).Normalized();
        Vector3 z = x.Cross(up).Normalized();
        return new Basis(x, up, z);
    }
}
