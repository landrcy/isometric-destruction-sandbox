using System;
using System.Collections.Generic;
using System.Numerics;
using DestructionSandbox.Data;
using DestructionSandbox.Voxel;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# physics &amp; voxel geometry math for all 4 Voxel Contraption Toys
/// (Rocket Thrusters, Spinning Motors, Hydraulic Pistons, Elastic Bungee Springs)
/// AND Live Voxel Sculpting / Material Painting.
/// 100% engine-agnostic and unit-tested directly in DestructionSandbox.Tests.
/// </summary>
public static class ContraptionMath
{
    // ---- Rocket Thruster ----
    public const float DefaultThrusterForceNewtons = 28_000f;
    public const float MaxThrusterSpeedMps = 34.0f;

    // ---- Spinning Motor ----
    public const float DefaultMotorSpeedRadPerSec = 7.5f;
    public const float TurboMotorSpeedRadPerSec = 13.0f;
    public const float DefaultMotorMaxImpulse = 2400f;

    // ---- Hydraulic Piston ----
    public const float DefaultPistonSpeedMps = 4.2f;
    public const float MinPistonStrokeMeters = 1.65f;
    public const float MaxPistonStrokeMeters = 3.25f;

    // ---- Elastic Bungee / Spring ----
    public const float DefaultSpringStiffnessNPerM = 9500f;
    public const float DefaultSpringDampingNPerMps = 220f;
    public const float MaxSpringForceNewtons = 65_000f;
    public const float MinSpringRestLengthMeters = 0.75f;

    // ---- Voxel Sculpting ----
    public static readonly float[] SculptBrushRadiiMeters = [0.375f, 0.625f, 1.00f];

    /// <summary>
    /// Computes the directional thrust force vector (Newtons) for an ignited voxel rocket thruster,
    /// smoothly tapering force above <see cref="MaxThrusterSpeedMps"/> so rocket cars &amp; contraptions
    /// rocket across the arena cinematically without tunneling out of bounds.
    /// </summary>
    public static Vector3 ComputeThrusterForceVector(
        Vector3 thrustDir,
        Vector3 bodyLinearVelocity,
        float baseForceNewtons = DefaultThrusterForceNewtons,
        bool isFiring = true)
    {
        if (!isFiring || baseForceNewtons <= 0f)
            return Vector3.Zero;

        float len = thrustDir.Length();
        if (len < 1e-5f)
            return Vector3.Zero;

        Vector3 dir = thrustDir / len;
        float speedAlong = Vector3.Dot(bodyLinearVelocity, dir);
        float speedFactor = speedAlong >= MaxThrusterSpeedMps
            ? 0.08f
            : Math.Clamp(1.0f - MathF.Max(0f, speedAlong - MaxThrusterSpeedMps * 0.72f) / (MaxThrusterSpeedMps * 0.35f), 0.12f, 1.0f);

        return dir * (baseForceNewtons * speedFactor);
    }

    /// <summary>
    /// Computes tangential impact velocity and masonry breach pressure for a motorized spinning voxel arm/blade.
    /// </summary>
    public static float ComputeMotorBladeImpactPressureKpa(float angularSpeedRadPerSec, float armRadiusMeters, float armMassKg)
    {
        float tipSpeed = MathF.Abs(angularSpeedRadPerSec) * MathF.Max(0.4f, armRadiusMeters);
        float massFactor = Math.Clamp(MathF.Sqrt(MathF.Max(40f, armMassKg) / 180f), 0.6f, 2.8f);
        return Math.Clamp(tipSpeed * tipSpeed * 3.4f * massFactor, 0f, 1450f);
    }

    /// <summary>
    /// Computes piston stroke length proportional to initial cylinder span, clamped to realistic industrial travel.
    /// </summary>
    public static float ComputePistonStrokeMeters(float retractedLengthMeters)
    {
        return Math.Clamp(retractedLengthMeters * 0.85f + 1.15f, MinPistonStrokeMeters, MaxPistonStrokeMeters);
    }

    /// <summary>
    /// Advances a hydraulic piston's current extension distance cleanly toward retracted (0) or fully extended (maxStroke).
    /// </summary>
    public static float StepPistonExtension(float currentExtMeters, bool extendCommand, float maxStrokeMeters, float speedMps, float dt)
    {
        float safeDt = Math.Clamp(dt, 0.001f, 0.05f);
        float target = extendCommand ? MathF.Max(0.25f, maxStrokeMeters) : 0f;
        float delta = target - currentExtMeters;
        float maxStep = MathF.Max(0.5f, speedMps) * safeDt;
        if (MathF.Abs(delta) <= maxStep)
            return target;
        return currentExtMeters + MathF.Sign(delta) * maxStep;
    }

    /// <summary>
    /// Computes real damped Hooke's Law elastic bungee/spring forces between points A and B.
    /// Pulls strongly together when stretched past restLength AND pushes apart softly when compressed below restLength!
    /// </summary>
    public static void ComputeSpringForce(
        Vector3 posA,
        Vector3 velA,
        Vector3 posB,
        Vector3 velB,
        float restLengthMeters,
        float stiffnessNPerM,
        float dampingNPerMps,
        out Vector3 forceOnA,
        out Vector3 forceOnB,
        out float stretchMeters)
    {
        Vector3 ab = posB - posA;
        float dist = ab.Length();
        if (dist < 1e-4f)
        {
            forceOnA = Vector3.Zero;
            forceOnB = Vector3.Zero;
            stretchMeters = -restLengthMeters;
            return;
        }

        Vector3 dirAtoB = ab / dist;
        stretchMeters = dist - MathF.Max(MinSpringRestLengthMeters, restLengthMeters);

        // Relative velocity along the spring axis (positive = separating)
        float relVelAlong = Vector3.Dot(velB - velA, dirAtoB);

        float springMag = stretchMeters * stiffnessNPerM + relVelAlong * dampingNPerMps;
        springMag = Math.Clamp(springMag, -MaxSpringForceNewtons, MaxSpringForceNewtons);

        forceOnA = dirAtoB * springMag;
        forceOnB = -forceOnA;
    }

    /// <summary>
    /// Generates 3D helical voxel coil waypoints between <paramref name="a"/> and <paramref name="b"/>
    /// so the 100% voxel spring visibly stretches and compresses in crisp zig-zag voxel coils!
    /// </summary>
    public static Vector3[] ComputeHelicalCoilPoints(
        Vector3 a,
        Vector3 b,
        int coilTurns = 7,
        int pointsPerTurn = 6,
        float coilRadiusMeters = 0.22f)
    {
        Vector3 ab = b - a;
        float len = ab.Length();
        int totalSegments = Math.Max(8, coilTurns * pointsPerTurn);
        var pts = new Vector3[totalSegments + 1];

        if (len < 1e-4f)
        {
            for (int i = 0; i < pts.Length; i++) pts[i] = a;
            return pts;
        }

        Vector3 fwd = ab / len;
        Vector3 refUp = MathF.Abs(fwd.Y) > 0.92f ? Vector3.UnitX : Vector3.UnitY;
        Vector3 right = Vector3.Normalize(Vector3.Cross(fwd, refUp));
        Vector3 up = Vector3.Cross(right, fwd);

        // Radius gently slims down slightly when stretched very taut, fattens slightly when compressed!
        float radius = Math.Clamp(coilRadiusMeters * (1.0f / MathF.Sqrt(Math.Clamp(len / 3.2f, 0.55f, 2.4f))), 0.11f, 0.30f);

        for (int i = 0; i <= totalSegments; i++)
        {
            float t = i / (float)totalSegments;
            Vector3 spine = Vector3.Lerp(a, b, t);
            // Taper cleanly into the anchor brackets at both ends
            float endTaper = Math.Clamp(MathF.Min(t, 1.0f - t) * 10.0f, 0f, 1f);
            float angle = t * coilTurns * MathF.Tau;
            Vector3 radial = (right * MathF.Cos(angle) + up * MathF.Sin(angle)) * (radius * endTaper);
            pts[i] = spine + radial;
        }

        return pts;
    }

    public static float GetSculptBrushRadius(int tier)
    {
        int idx = Math.Clamp(tier, 0, SculptBrushRadiiMeters.Length - 1);
        return SculptBrushRadiiMeters[idx];
    }

    /// <summary>
    /// Live Voxel Sculpting — ADD: adds a rounded micro-voxel sphere of <paramref name="mat"/> into air cells
    /// with natural per-voxel color variation and 100% lossless Time Rewind recording.
    /// </summary>
    public static int ApplySculptAdd(
        VoxelWorldCore world,
        Vector3 worldCenter,
        float radiusMeters,
        VoxelMaterial mat,
        float simTime,
        bool recordMutation = true,
        byte buildingId = 154)
    {
        int rVox = Math.Clamp((int)MathF.Ceiling(radiusMeters / VoxelConstants.VoxelSize), 1, 10);
        int cx = (int)MathF.Floor(worldCenter.X / VoxelConstants.VoxelSize);
        int cy = (int)MathF.Floor(worldCenter.Y / VoxelConstants.VoxelSize);
        int cz = (int)MathF.Floor(worldCenter.Z / VoxelConstants.VoxelSize);
        float rSq = radiusMeters * radiusMeters;

        int added = 0;
        for (int dy = -rVox; dy <= rVox; dy++)
        {
            int wy = cy + dy;
            if (wy < 0) continue;
            float wyM = (wy + 0.5f) * VoxelConstants.VoxelSize;
            float dyM = wyM - worldCenter.Y;
            for (int dz = -rVox; dz <= rVox; dz++)
            {
                int wz = cz + dz;
                float dzM = (wz + 0.5f) * VoxelConstants.VoxelSize - worldCenter.Z;
                for (int dx = -rVox; dx <= rVox; dx++)
                {
                    int wx = cx + dx;
                    float dxM = (wx + 0.5f) * VoxelConstants.VoxelSize - worldCenter.X;
                    if (dxM * dxM + dyM * dyM + dzM * dzM > rSq)
                        continue;

                    var wc = new VoxelCoord(wx, wy, wz);
                    if (!world.GetVoxel(wc).IsAir)
                        continue;

                    uint h = (uint)(wx * 73856093 ^ wy * 19349663 ^ wz * 83492791);
                    byte cv = (byte)(96 + (h & 63u));
                    world.SetVoxel(wc, VoxelCell.Create(mat, cv, buildingId), recordMutation, simTime);
                    added++;
                }
            }
        }
        return added;
    }

    /// <summary>
    /// Live Voxel Sculpting — CARVE: chisels solid static micro-voxels cleanly to Air inside <paramref name="radiusMeters"/>
    /// with 100% lossless Time Rewind recording.
    /// </summary>
    public static int ApplySculptCarve(
        VoxelWorldCore world,
        Vector3 worldCenter,
        float radiusMeters,
        float simTime,
        bool recordMutation = true)
    {
        int rVox = Math.Clamp((int)MathF.Ceiling(radiusMeters / VoxelConstants.VoxelSize), 1, 10);
        int cx = (int)MathF.Floor(worldCenter.X / VoxelConstants.VoxelSize);
        int cy = (int)MathF.Floor(worldCenter.Y / VoxelConstants.VoxelSize);
        int cz = (int)MathF.Floor(worldCenter.Z / VoxelConstants.VoxelSize);
        float rSq = radiusMeters * radiusMeters;

        int carved = 0;
        for (int dy = -rVox; dy <= rVox; dy++)
        {
            int wy = cy + dy;
            if (wy < 0) continue;
            float dyM = (wy + 0.5f) * VoxelConstants.VoxelSize - worldCenter.Y;
            for (int dz = -rVox; dz <= rVox; dz++)
            {
                int wz = cz + dz;
                float dzM = (wz + 0.5f) * VoxelConstants.VoxelSize - worldCenter.Z;
                for (int dx = -rVox; dx <= rVox; dx++)
                {
                    int wx = cx + dx;
                    float dxM = (wx + 0.5f) * VoxelConstants.VoxelSize - worldCenter.X;
                    if (dxM * dxM + dyM * dyM + dzM * dzM > rSq)
                        continue;

                    var wc = new VoxelCoord(wx, wy, wz);
                    if (world.GetVoxel(wc).IsAir)
                        continue;

                    world.SetVoxel(wc, VoxelCell.Air, recordMutation, simTime);
                    carved++;
                }
            }
        }
        return carved;
    }

    /// <summary>
    /// Live Voxel Painting — PAINT: converts existing solid voxels inside <paramref name="radiusMeters"/>
    /// in-place to <paramref name="targetMaterial"/> (preserving shape while transforming durability &amp; visuals!),
    /// 100% reversible with lossless Time Rewind.
    /// </summary>
    public static int ApplySculptPaint(
        VoxelWorldCore world,
        Vector3 worldCenter,
        float radiusMeters,
        VoxelMaterial targetMaterial,
        float simTime,
        bool recordMutation = true)
    {
        int rVox = Math.Clamp((int)MathF.Ceiling(radiusMeters / VoxelConstants.VoxelSize), 1, 10);
        int cx = (int)MathF.Floor(worldCenter.X / VoxelConstants.VoxelSize);
        int cy = (int)MathF.Floor(worldCenter.Y / VoxelConstants.VoxelSize);
        int cz = (int)MathF.Floor(worldCenter.Z / VoxelConstants.VoxelSize);
        float rSq = radiusMeters * radiusMeters;

        int painted = 0;
        for (int dy = -rVox; dy <= rVox; dy++)
        {
            int wy = cy + dy;
            if (wy < 0) continue;
            float dyM = (wy + 0.5f) * VoxelConstants.VoxelSize - worldCenter.Y;
            for (int dz = -rVox; dz <= rVox; dz++)
            {
                int wz = cz + dz;
                float dzM = (wz + 0.5f) * VoxelConstants.VoxelSize - worldCenter.Z;
                for (int dx = -rVox; dx <= rVox; dx++)
                {
                    int wx = cx + dx;
                    float dxM = (wx + 0.5f) * VoxelConstants.VoxelSize - worldCenter.X;
                    if (dxM * dxM + dyM * dyM + dzM * dzM > rSq)
                        continue;

                    var wc = new VoxelCoord(wx, wy, wz);
                    VoxelCell old = world.GetVoxel(wc);
                    if (old.IsAir || old.Material == targetMaterial)
                        continue;

                    VoxelCell repainted = VoxelCell.Create(targetMaterial, old.ColorVar, old.BuildingId);
                    world.SetVoxel(wc, repainted, recordMutation, simTime);
                    painted++;
                }
            }
        }
        return painted;
    }
}
