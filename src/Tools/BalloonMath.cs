using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# multi-colored voxel balloon buoyancy, bouquet fan-out, and string-tether math.
/// Supports 10 vibrant candy balloon colors that pull upward on rubble, props, cars, trucks, and static chunks.
/// Shared identically by BalloonTool and headless unit tests.
/// </summary>
public static class BalloonMath
{
    public const float BalloonLiftNewtons = 7200f;
    public const float MaxBalloonRiseSpeedMps = 4.6f;
    public const float HoverCeilingMeters = 21.0f;
    public const int StaticRipBalloonThreshold = 3;
    public const float DefaultStringLengthMeters = 3.2f;

    /// <summary>
    /// 10 rich, cheerful, distinct balloon colors (RGB in 0..1) — zero muddy grays or neon washout.
    /// </summary>
    public static readonly (string Name, float R, float G, float B)[] Palette =
    [
        ("Crimson Red",     0.94f, 0.22f, 0.28f),
        ("Sky Blue",        0.18f, 0.62f, 0.98f),
        ("Sunshine Yellow", 0.99f, 0.82f, 0.14f),
        ("Emerald Green",   0.16f, 0.80f, 0.42f),
        ("Hot Pink",        0.98f, 0.30f, 0.66f),
        ("Tangerine",       0.99f, 0.48f, 0.13f),
        ("Royal Purple",    0.60f, 0.30f, 0.96f),
        ("Mint Cyan",       0.14f, 0.86f, 0.78f),
        ("Coral Rose",      0.98f, 0.40f, 0.38f),
        ("Electric Lime",   0.58f, 0.88f, 0.16f)
    ];

    public static (string Name, float R, float G, float B) GetColor(int colorIndex)
    {
        int idx = ((colorIndex % Palette.Length) + Palette.Length) % Palette.Length;
        return Palette[idx];
    }

    /// <summary>
    /// Staggered string lengths (2.55m .. 4.30m) so clusters form a lush tiered bouquet without balloons clipping!
    /// </summary>
    public static float ComputeStringLength(int slotIndex)
    {
        int mod = ((slotIndex % 7) + 7) % 7;
        return 2.60f + mod * 0.27f;
    }

    /// <summary>
    /// Gentle horizontal bouquet spread vector so multiple balloons tied near the same point fan out naturally.
    /// </summary>
    public static Vector3 ComputeBouquetSpreadOffset(int slotIndex, float radiusMeters = 0.68f)
    {
        if (slotIndex == 0)
            return new Vector3(0f, 0f, 0f);
        float angle = slotIndex * 2.3999632f; // Golden-angle spiral for clean non-overlapping balloon clusters!
        float r = radiusMeters * Math.Clamp(0.65f + 0.18f * MathF.Sqrt(slotIndex), 0.65f, 1.45f);
        return new Vector3(MathF.Cos(angle) * r, 0f, MathF.Sin(angle) * r);
    }

    /// <summary>
    /// Computes net upward buoyancy acceleration (m/s^2) exerted by <paramref name="balloonCount"/> balloons on a body
    /// of <paramref name="bodyMassKg"/> kg. Automatically caps gentle rise velocity and softly hovers near the ceiling!
    /// </summary>
    public static float ComputeUpwardLiftAccelMps2(
        int balloonCount,
        float bodyMassKg,
        float currentAltMeters,
        float currentVelY)
    {
        if (balloonCount <= 0)
            return 0f;

        float safeMass = MathF.Max(18f, bodyMassKg);
        float rawUpAccel = (balloonCount * BalloonLiftNewtons) / safeMass;

        // Soft hover ceiling fade from 16m -> 21m so lifted cars & rubble float gracefully in frame!
        if (currentAltMeters >= HoverCeilingMeters)
        {
            // Gentle neutral buoyancy hovering near ceiling
            float targetVy = (HoverCeilingMeters - currentAltMeters) * 0.85f;
            float hoverCorrection = 9.81f + (targetVy - currentVelY) * 2.6f;
            return Math.Clamp(hoverCorrection, 0f, MathF.Min(rawUpAccel, 14.0f));
        }

        float ceilingFactor = currentAltMeters > HoverCeilingMeters - 4.5f
            ? Math.Clamp((HoverCeilingMeters - currentAltMeters) / 4.5f, 0.25f, 1.0f)
            : 1.0f;

        // Smooth air-drag limit so light objects don't launch at Mach 5 — they float up gently like real balloons!
        float maxRise = MaxBalloonRiseSpeedMps * ceilingFactor;
        float netAccel = rawUpAccel;
        if (currentVelY > maxRise)
        {
            // Only counteract gravity + gentle speed damping once at terminal balloon rise speed
            float excess = currentVelY - maxRise;
            netAccel = MathF.Min(rawUpAccel, MathF.Max(0f, 9.81f - excess * 4.5f));
        }

        return Math.Clamp(netAccel, 0f, 24.0f);
    }

    /// <summary>
    /// Integrates a single floating voxel balloon's 3D head position tethered to <paramref name="anchorWorld"/>
    /// by a taut string of length <paramref name="stringLength"/>, with organic wind sway &amp; buoyancy bobbing.
    /// </summary>
    public static Vector3 StepBalloonHeadPosition(
        Vector3 currentHead,
        Vector3 anchorWorld,
        Vector3 bouquetSpread,
        float stringLength,
        float simTime,
        float phaseSeed,
        float dt)
    {
        float safeDt = Math.Clamp(dt, 0.001f, 0.045f);
        float swayX = MathF.Sin(simTime * 1.85f + phaseSeed) * 0.28f;
        float swayZ = MathF.Cos(simTime * 1.45f + phaseSeed * 1.37f) * 0.24f;
        float bobY = MathF.Sin(simTime * 2.40f + phaseSeed * 0.71f) * 0.14f;

        Vector3 desiredHead = anchorWorld
            + new Vector3(bouquetSpread.X + swayX, stringLength + bobY, bouquetSpread.Z + swayZ);

        // Smoothly pull balloon head toward its buoyant equilibrium directly above the anchor
        float follow = 1.0f - MathF.Exp(-7.5f * safeDt);
        Vector3 next = Vector3.Lerp(currentHead, desiredHead, follow);

        // Enforce exact string-length tether constraint so the balloon never stretches past its string!
        Vector3 delta = next - anchorWorld;
        float dist = delta.Length();
        if (dist > stringLength && dist > 1e-5f)
            next = anchorWorld + (delta / dist) * stringLength;
        if (next.Y < anchorWorld.Y + 0.55f)
            next.Y = anchorWorld.Y + 0.55f;

        return next;
    }

    public const float VoxelBalloonCellSize = 0.105f;

    /// <summary>
    /// Generates a 100% pure 3D voxel grid for a classic plump teardrop/pear balloon silhouette
    /// (pinched voxel tie-knot at y=0 -> tapered lower body -> wide plump upper belly -> rounded voxel crown).
    /// Returns a 3D occupancy array [X, Y, Z] centered on X/Z with Y starting at 0.
    /// </summary>
    public static bool[,,] GenerateVoxelBalloonGrid(out int sizeX, out int sizeY, out int sizeZ, out int solidCount)
    {
        // Per-layer radius in voxel units for an unmistakable classic teardrop balloon silhouette!
        // y=0: tie-knot; y=1: pinched neck; y=2..11: classic pear/teardrop balloon dome!
        ReadOnlySpan<float> layerRadii =
        [
            1.10f, // y=0  flared tie-knot base (5-voxel cross)
            0.55f, // y=1  pinched tie-neck (center voxel)
            1.85f, // y=2  lower taper
            2.95f, // y=3  expanding lower belly
            3.85f, // y=4  mid-lower belly
            4.55f, // y=5  wide mid belly
            4.95f, // y=6  widest plump upper-mid belly!
            4.95f, // y=7  plump upper belly
            4.65f, // y=8  upper dome
            4.05f, // y=9  rounding shoulder
            3.10f, // y=10 upper crown
            1.95f  // y=11 top cap
        ];

        const int halfXZ = 5;
        sizeX = halfXZ * 2 + 1;    // 11 voxels (~1.15m wide)
        sizeY = layerRadii.Length; // 12 voxels (~1.26m tall)
        sizeZ = halfXZ * 2 + 1;    // 11 voxels
        var grid = new bool[sizeX, sizeY, sizeZ];
        solidCount = 0;

        for (int y = 0; y < sizeY; y++)
        {
            float r = layerRadii[y];
            float r2 = r * r;
            for (int z = 0; z < sizeZ; z++)
            {
                float dz = z - halfXZ;
                for (int x = 0; x < sizeX; x++)
                {
                    float dx = x - halfXZ;
                    bool inside = y == 0
                        ? (MathF.Abs(dx) + MathF.Abs(dz) <= 1.01f) // crisp 5-voxel cross tie-knot
                        : (dx * dx + dz * dz <= r2);
                    if (inside)
                    {
                        grid[x, y, z] = true;
                        solidCount++;
                    }
                }
            }
        }

        return grid;
    }
}
