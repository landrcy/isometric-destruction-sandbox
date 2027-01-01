using System;
using System.Numerics;

namespace DestructionSandbox.Tools;

/// <summary>
/// Pure-C# multi-limb voxel rope solver (length-based limb count, Verlet + PBD distance constraint chain,
/// catenary sag, floor collision, and two-way rigidbody tension impulse math).
/// Shared identically by RopeTool and headless unit tests.
/// </summary>
public static class RopeMath
{
    public const float SegmentLengthMeters = 0.42f;
    public const float RopeRadiusMeters = 0.14f;
    public const int MinLimbs = 3;
    public const int MaxLimbs = 32;
    public const float DefaultSlackFactor = 1.03f;
    public const float GravityMps2 = 9.81f;

    /// <summary>
    /// Computes how many discrete voxel limbs (segments) a rope spanning <paramref name="distanceMeters"/> has.
    /// Longer spans automatically produce proportionally more voxel rope limbs.
    /// </summary>
    public static int ComputeLimbCount(float distanceMeters)
    {
        if (distanceMeters <= 0.05f) return MinLimbs;
        int count = (int)MathF.Round(distanceMeters / SegmentLengthMeters);
        return Math.Clamp(count, MinLimbs, MaxLimbs);
    }

    public static float ComputeRestLength(float initialDistanceMeters, float slackFactor = DefaultSlackFactor)
    {
        return MathF.Max(0.45f, initialDistanceMeters * Math.Clamp(slackFactor, 1.0f, 1.20f));
    }

    /// <summary>
    /// Computes the two-way elastic-taut pulling impulse vectors applied to dynamic endpoint A and B
    /// whenever their separation exceeds the rope's total rest length.
    /// </summary>
    public static float ComputeEndpointTensionPull(
        Vector3 worldA,
        Vector3 worldB,
        float restLengthMeters,
        out Vector3 dirAtoB,
        out float stretchMeters)
    {
        Vector3 delta = worldB - worldA;
        float dist = delta.Length();
        if (dist <= restLengthMeters + 0.01f || dist < 1e-5f)
        {
            dirAtoB = Vector3.Zero;
            stretchMeters = 0f;
            return 0f;
        }

        dirAtoB = delta / dist;
        stretchMeters = dist - restLengthMeters;
        // Crisp progressive stiffness so tethered cars tow cleanly & hanging slabs never rubber-band wildly
        return Math.Clamp(stretchMeters * 28.0f + stretchMeters * stretchMeters * 18.0f, 0f, 110.0f);
    }

    /// <summary>
    /// Multi-limb Verlet/PBD voxel rope chain simulated in 3D with exact distance constraints,
    /// floor contact, and solid-voxel / obstacle collision projection.
    /// </summary>
    public sealed class VoxelRopeChain
    {
        public Vector3[] Nodes { get; }
        public Vector3[] PrevNodes { get; }
        public int LimbCount => Nodes.Length - 1;
        public float LimbLength { get; }
        public float TotalRestLength => LimbCount * LimbLength;

        public VoxelRopeChain(Vector3 startA, Vector3 startB, float slackFactor = DefaultSlackFactor)
        {
            float dist = Vector3.Distance(startA, startB);
            int limbs = ComputeLimbCount(dist);
            float restLen = ComputeRestLength(dist, slackFactor);
            LimbLength = restLen / limbs;

            Nodes = new Vector3[limbs + 1];
            PrevNodes = new Vector3[limbs + 1];

            for (int i = 0; i <= limbs; i++)
            {
                float t = i / (float)limbs;
                Vector3 p = Vector3.Lerp(startA, startB, t);
                // Tiny initial parabolic sag so straight horizontal ropes settle naturally on tick 1
                p.Y = MathF.Max(RopeRadiusMeters, p.Y - 4f * t * (1f - t) * MathF.Min(0.22f, dist * 0.03f));
                Nodes[i] = p;
                PrevNodes[i] = p;
            }
        }

        public void StepVerlet(
            float dt,
            Vector3 anchorA,
            bool pinA,
            Vector3 anchorB,
            bool pinB,
            float floorY = RopeRadiusMeters,
            int solverIterations = 12,
            Func<Vector3, Vector3>? resolveSolidCollision = null)
        {
            float safeDt = Math.Clamp(dt, 0.001f, 0.045f);
            float dt2 = safeDt * safeDt;
            Vector3 grav = new(0f, -GravityMps2, 0f);
            const float airDamp = 0.986f;

            int last = Nodes.Length - 1;
            for (int i = 0; i <= last; i++)
            {
                if ((i == 0 && pinA) || (i == last && pinB))
                    continue;

                Vector3 cur = Nodes[i];
                Vector3 vel = (cur - PrevNodes[i]) * airDamp;
                float vLen = vel.Length();
                if (vLen > 1.25f)
                    vel *= 1.25f / vLen;

                PrevNodes[i] = cur;
                Vector3 next = cur + vel + grav * dt2;
                if (next.Y < floorY)
                {
                    next.Y = floorY;
                    PrevNodes[i] = Vector3.Lerp(PrevNodes[i], next, 0.22f);
                }
                if (resolveSolidCollision != null)
                {
                    Vector3 pushed = resolveSolidCollision(next);
                    if (Vector3.DistanceSquared(pushed, next) > 1e-6f)
                    {
                        next = pushed;
                        PrevNodes[i] = Vector3.Lerp(PrevNodes[i], next, 0.28f);
                    }
                }
                Nodes[i] = next;
            }

            if (pinA) { Nodes[0] = anchorA; PrevNodes[0] = anchorA; }
            if (pinB) { Nodes[last] = anchorB; PrevNodes[last] = anchorB; }

            int iters = Math.Clamp(solverIterations, 4, 24);
            for (int iter = 0; iter < iters; iter++)
            {
                for (int i = 0; i < last; i++)
                {
                    bool locked0 = (i == 0 && pinA);
                    bool locked1 = (i + 1 == last && pinB);
                    if (locked0 && locked1) continue;

                    Vector3 d = Nodes[i + 1] - Nodes[i];
                    float len = d.Length();
                    if (len < 1e-6f) continue;

                    float diff = (len - LimbLength) / len;
                    Vector3 corr = d * diff;

                    if (locked0)
                    {
                        Nodes[i + 1] -= corr;
                    }
                    else if (locked1)
                    {
                        Nodes[i] += corr;
                    }
                    else
                    {
                        Nodes[i] += corr * 0.5f;
                        Nodes[i + 1] -= corr * 0.5f;
                    }
                }

                if (pinA) Nodes[0] = anchorA;
                if (pinB) Nodes[last] = anchorB;

                bool runSolidPass = resolveSolidCollision != null && (iter == iters - 1 || (iter & 3) == 3);
                for (int i = 0; i <= last; i++)
                {
                    if ((i == 0 && pinA) || (i == last && pinB)) continue;
                    if (Nodes[i].Y < floorY) Nodes[i].Y = floorY;
                    if (runSolidPass)
                        Nodes[i] = resolveSolidCollision!(Nodes[i]);
                }
            }
        }
    }
}
