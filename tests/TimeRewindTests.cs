using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using DestructionSandbox.Rewind;

namespace DestructionSandbox.Tests;

public static class TimeRewindTests
{
    private const string Suite = "15s Continuous Time Rewind";

    public static void Register(TestRunner runner)
    {
        Console.WriteLine();
        Console.WriteLine($"[{Suite}]");

        runner.Run(Suite, "Records 300 frames @ 20Hz (15s) for 250 bodies + discrete events & ring wraparound", () =>
        {
            var core = new TimeRewindCore(
                capacityFrames: TimeRewindCore.DefaultCapacityFrames,
                sampleRateHz: TimeRewindCore.DefaultSampleRateHz,
                initialBodyCapacity: 256
            );

            Assert.Equal(300, core.CapacityFrames, "CapacityFrames");
            Assert.Near(20.0f, core.SampleRateHz, 1e-4f, "SampleRateHz");
            Assert.Near(15.0f, core.MaxDurationSeconds, 1e-4f, "MaxDurationSeconds");

            const int bodyCount = 250;
            var frameBuf = new BodySample[bodyCount];

            // Record 300 frames (t = 0.00 .. 14.95s) + 10 discrete events
            var swRecord = Stopwatch.StartNew();
            for (int f = 0; f < 300; f++)
            {
                float t = f * 0.05f;
                FillSimulatedBodies(frameBuf, t);
                core.RecordFrame(t, frameBuf.AsSpan());

                if (f % 30 == 15)
                {
                    int kind = (f / 30) % 2 == 0 ? 2 : 6; // PieceFractured (2) / FireIgnited (6)
                    core.RecordDiscreteEvent(t, kind, 1000 + f, $"{{\"frame\":{f}}}");
                }
            }
            swRecord.Stop();

            double avgRecordMs = swRecord.Elapsed.TotalMilliseconds / 300.0;
            runner.RecordBenchmark("TimeRewindCore (250 bodies)", "Avg RecordFrame @20Hz", avgRecordMs, "ms", "< 0.5 ms");

            Assert.Equal(300, core.BufferedFrameCount, "Full 300-frame buffer");
            Assert.Near(0.0f, core.OldestTimestamp, 1e-4f, "OldestTimestamp == 0");
            Assert.Near(14.95f, core.NewestTimestamp, 1e-3f, "NewestTimestamp == 14.95");
            Assert.Near(14.95f, core.TotalBufferedSpanSeconds, 1e-3f, "TotalBufferedSpanSeconds");
            Assert.Equal(10, core.DiscreteEventCount, "10 discrete events retained in 15s window");
            Assert.Less(avgRecordMs, 0.5, "RecordFrame must be < 0.5ms for 250 bodies");

            // Record 40 more frames (t = 15.00 .. 16.95s) -> ring wraps, oldest event (t=0.75s) expires!
            for (int f = 300; f < 340; f++)
            {
                float t = f * 0.05f;
                FillSimulatedBodies(frameBuf, t);
                core.RecordFrame(t, frameBuf.AsSpan());
            }

            Assert.Equal(300, core.BufferedFrameCount, "Ring buffer remains capped at 300");
            Assert.Near(2.00f, core.OldestTimestamp, 1e-3f, "OldestTimestamp advanced to 2.00s");
            Assert.Near(16.95f, core.NewestTimestamp, 1e-3f, "NewestTimestamp == 16.95s");
            // Event at frame 15 (t=0.75s) was strictly before 2.00s so it must have aged out
            Assert.Equal(9, core.DiscreteEventCount, "Aged discrete event (< OldestTimestamp) trimmed");

            return $"300f x 250 bodies, avgRecord={avgRecordMs:F4}ms, ring wrap & event aging verified";
        });

        runner.Run(Suite, "Smooth Lerp/Slerp interpolated sampling between keyframes & reverse event stream", () =>
        {
            var core = new TimeRewindCore(capacityFrames: 300, sampleRateHz: 20f, initialBodyCapacity: 64);

            var q0 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0f);
            var q1 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f); // 90 deg

            var s0 = new BodySample[]
            {
                new(1, new Vector3(0f, 10f, 0f), q0, new Vector3(2f, -4f, 0f), new Vector3(0f, 1f, 0f), false),
                new(2, new Vector3(5f, 2f, -3f), q0, new Vector3(-1f, 0f, 3f), new Vector3(0.5f, 0f, 0f), false)
            };
            var s1 = new BodySample[]
            {
                new(1, new Vector3(4f, 6f, 2f), q1, new Vector3(6f, -8f, 4f), new Vector3(0f, 3f, 0f), false),
                new(2, new Vector3(3f, 4f, 1f), q1, new Vector3(-3f, 2f, 5f), new Vector3(1.5f, 0f, 0f), false)
            };

            core.RecordFrame(1.00f, s0.AsSpan());
            core.RecordDiscreteEvent(1.01f, 2, 101, "{\"op\":\"fracture\"}");
            core.RecordDiscreteEvent(1.04f, 6, 102, "{\"op\":\"ignite\"}");
            core.RecordFrame(1.05f, s1.AsSpan());

            var sampled = new List<BodySample>(16);

            // Sample at alpha = 0.25, 0.50, 0.75
            float[] alphas = [0.25f, 0.50f, 0.75f];
            foreach (float a in alphas)
            {
                float t = 1.00f + 0.05f * a;
                int count = core.SampleAt(t, sampled);
                Assert.Equal(2, count, $"Sample count at alpha={a}");

                BodySample b1 = FindBody(sampled, 1);
                Vector3 expectedPos = Vector3.Lerp(s0[0].Pos, s1[0].Pos, a);
                Vector3 expectedVel = Vector3.Lerp(s0[0].LinVel, s1[0].LinVel, a);
                Vector3 expectedAng = Vector3.Lerp(s0[0].AngVel, s1[0].AngVel, a);
                Quaternion expectedRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f * a);

                Assert.Near(expectedPos.X, b1.Pos.X, 1e-4f, $"Pos.X @ alpha={a}");
                Assert.Near(expectedPos.Y, b1.Pos.Y, 1e-4f, $"Pos.Y @ alpha={a}");
                Assert.Near(expectedPos.Z, b1.Pos.Z, 1e-4f, $"Pos.Z @ alpha={a}");
                Assert.Near(expectedVel.X, b1.LinVel.X, 1e-4f, $"LinVel.X @ alpha={a}");
                Assert.Near(expectedVel.Y, b1.LinVel.Y, 1e-4f, $"LinVel.Y @ alpha={a}");
                Assert.Near(expectedAng.Y, b1.AngVel.Y, 1e-4f, $"AngVel.Y @ alpha={a}");

                float qDot = MathF.Abs(Quaternion.Dot(expectedRot, b1.Rot));
                Assert.Greater(qDot, 0.9999f, $"Quaternion Slerp match @ alpha={a}");
            }

            // StepRewind should cross events in exact reverse chronological order (1.04 then 1.01)
            var undone = new List<RewindDiscreteEvent>();
            Assert.True(core.BeginRewind(), "BeginRewind succeeds");
            bool hasMore = core.StepRewind(0.025f, sampled, undone, speedMultiplier: 1.0f); // cursor 1.05 -> 1.025
            Assert.True(hasMore, "Still has history past 1.025");
            Assert.Equal(1, undone.Count, "Crossed event at 1.04");
            Assert.Equal(102, undone[0].TargetId, "Newest event undone first");

            hasMore = core.StepRewind(0.030f, sampled, undone, speedMultiplier: 1.0f); // cursor 1.025 -> 1.00
            Assert.False(hasMore, "Reached OldestTimestamp");
            Assert.Equal(1, undone.Count, "Crossed event at 1.01");
            Assert.Equal(101, undone[0].TargetId, "Older event undone second");

            return "Lerp/Slerp exact to 1e-4, reverse discrete event order verified";
        });

        runner.Run(Suite, "Void-fall parking retains < 15s, expires > 15s, and pulls back on rewind", () =>
        {
            var core = new TimeRewindCore(capacityFrames: 300, sampleRateHz: 20f, initialBodyCapacity: 16);

            // Body 77 falls into void at t=2.0s; Body 88 falls into void at t=11.0s
            var sampleBuf = new BodySample[2];
            for (int f = 0; f <= 330; f++) // t = 0.00 .. 16.50s
            {
                float t = f * 0.05f;
                float y77 = t < 2.0f ? 10f - t * 26f : -42f;
                float y88 = t < 11.0f ? 15f - MathF.Max(0f, t - 8.0f) * 19f : -42f;

                if (MathF.Abs(t - 2.0f) < 0.01f)
                    Assert.True(core.ParkVoidBody(77, t, new Vector3(0f, y77, 0f), Quaternion.Identity, new Vector3(0f, -26f, 0f), Vector3.Zero), "Park body 77");
                if (MathF.Abs(t - 11.0f) < 0.01f)
                    Assert.True(core.ParkVoidBody(88, t, new Vector3(4f, y88, 0f), Quaternion.Identity, new Vector3(0f, -19f, 0f), Vector3.Zero), "Park body 88");

                sampleBuf[0] = new BodySample(77, new Vector3(0f, y77, 0f), Quaternion.Identity, new Vector3(0f, -26f, 0f), Vector3.Zero, y77 <= -40f);
                sampleBuf[1] = new BodySample(88, new Vector3(4f, y88, 0f), Quaternion.Identity, new Vector3(0f, -19f, 0f), Vector3.Zero, y88 <= -40f);
                core.RecordFrame(t, sampleBuf.AsSpan());
            }

            // At t = 16.50s: Body 77 age = 14.5s (< 15s) -> MUST still be parked!
            Assert.True(core.IsBodyParkedInVoid(77), "Body 77 must remain parked at age 14.5s (< 15s)");
            Assert.True(core.IsBodyParkedInVoid(88), "Body 88 must remain parked at age 5.5s (< 15s)");
            Assert.Equal(0, core.PendingExpiredVoidBodyCount, "No void bodies expired before 15s");

            // Advance past t = 17.20s (Body 77 age = 15.2s > 15.0s -> expires!)
            for (int f = 331; f <= 344; f++)
            {
                float t = f * 0.05f;
                sampleBuf[0] = new BodySample(77, new Vector3(0f, -42f, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero, true);
                sampleBuf[1] = new BodySample(88, new Vector3(4f, -42f, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero, true);
                core.RecordFrame(t, sampleBuf.AsSpan());
            }

            Assert.False(core.IsBodyParkedInVoid(77), "Body 77 must expire once age > 15s");
            Assert.True(core.IsBodyParkedInVoid(88), "Body 88 still within 15s grace window");
            var expired = new List<int>();
            int drained = core.DrainExpiredVoidBodies(expired);
            Assert.Equal(1, drained, "1 expired void body drained");
            Assert.Equal(77, expired[0], "Drained ID is 77");

            // Rewind back to t = 9.0s where Body 88 was at Y = -4.0m (well above -38m unpark threshold!)
            var outSamples = new List<BodySample>(4);
            core.BeginRewind();
            core.SeekRewindCursor(9.0f, outSamples);
            var commit = core.CommitRewindCursor();

            Assert.False(core.IsBodyParkedInVoid(88), "Body 88 un-parked after rewinding above Y=-38m");
            Assert.True(Contains(commit.UnparkedBodyIds, 88), "Commit reports body 88 in UnparkedBodyIds");
            var restored88 = FindBody(commit.RestoredBodies, 88);
            Assert.Greater(restored88.Pos.Y, -38f, "Body 88 restored above -38m");
            Assert.False(restored88.WasParkedInVoid, "Body 88 WasParkedInVoid cleared on unpark");

            return "14.5s retained, 15.2s expired, rewind un-parked body 88 above Y=-38m";
        });

        runner.Run(Suite, "Mid-collapse CommitRewindCursor restores exact velocities & truncates future frames/events", () =>
        {
            var core = new TimeRewindCore(capacityFrames: 300, sampleRateHz: 20f, initialBodyCapacity: 256);
            const int bodyCount = 250;
            var frameBuf = new BodySample[bodyCount];

            for (int f = 0; f < 300; f++)
            {
                float t = f * 0.05f;
                FillSimulatedBodies(frameBuf, t);
                core.RecordFrame(t, frameBuf.AsSpan());
            }

            // Record discrete events before and after our target commit timestamp (7.225s)
            core.RecordDiscreteEvent(3.0f, 2, 10, "{}");
            core.RecordDiscreteEvent(6.0f, 3, 20, "{}");
            core.RecordDiscreteEvent(10.0f, 5, 30, "{}");
            core.RecordDiscreteEvent(13.5f, 6, 40, "{}");
            Assert.Equal(4, core.DiscreteEventCount, "4 events before rewind");

            // Benchmark interpolated sampling across 250 bodies
            var sampled = new List<BodySample>(bodyCount);
            const int sampleIters = 200;
            var swSample = Stopwatch.StartNew();
            for (int i = 0; i < sampleIters; i++)
            {
                float t = 1.025f + (i % 100) * 0.123f;
                core.SampleAt(t, sampled);
            }
            swSample.Stop();
            double avgSampleMs = swSample.Elapsed.TotalMilliseconds / sampleIters;
            runner.RecordBenchmark("TimeRewindCore (250 bodies)", "Avg SampleAt Lerp/Slerp", avgSampleMs, "ms", "< 0.5 ms");
            Assert.Less(avgSampleMs, 0.5, "SampleAt must be < 0.5ms for 250 bodies");

            // Rewind mid-collapse to t = 7.225s (halfway between frame 144 @ 7.20s and frame 145 @ 7.25s)
            var undone = new List<RewindDiscreteEvent>();
            core.BeginRewind();
            core.SeekRewindCursor(7.225f, sampled, undone);
            Assert.Equal(2, undone.Count, "Undid 2 future events (13.5s and 10.0s)");
            Assert.Equal(40, undone[0].TargetId, "13.5s event undone first");
            Assert.Equal(30, undone[1].TargetId, "10.0s event undone second");

            RewindCommitResult commit = core.CommitRewindCursor();
            Assert.False(core.IsRewinding, "IsRewinding false after commit");
            Assert.Near(7.225f, commit.CommittedTime, 1e-4f, "CommittedTime");
            Assert.Equal(155, commit.TruncatedFrameCount, "Truncated frames 145..299 (155 frames)");
            Assert.Equal(2, commit.TruncatedEventCount, "Truncated 2 future events");
            Assert.Equal(2, core.DiscreteEventCount, "2 past events retained");
            Assert.Near(7.225f, core.NewestTimestamp, 1e-3f, "NewestTimestamp == committedTime");
            Assert.Equal(bodyCount, commit.RestoredBodies.Count, "All 250 bodies restored");

            // Verify exact velocity restoration for multiple bodies at t = 7.225s
            foreach (int checkId in new[] { 1, 50, 125, 250 })
            {
                var restored = FindBody(commit.RestoredBodies, checkId);
                ComputeExpectedKinematics(checkId, 7.225f, out var expPos, out var expVel, out var expAng);
                Assert.Near(expPos.X, restored.Pos.X, 1e-3f, $"Body {checkId} Pos.X");
                Assert.Near(expPos.Y, restored.Pos.Y, 1e-3f, $"Body {checkId} Pos.Y");
                Assert.Near(expVel.X, restored.LinVel.X, 1e-3f, $"Body {checkId} LinVel.X");
                Assert.Near(expVel.Y, restored.LinVel.Y, 1e-3f, $"Body {checkId} LinVel.Y");
                Assert.Near(expAng.Y, restored.AngVel.Y, 1e-3f, $"Body {checkId} AngVel.Y");
            }

            // Live recording resumes cleanly after commit
            int countAfterCommit = core.BufferedFrameCount;
            FillSimulatedBodies(frameBuf, 7.275f);
            core.RecordFrame(7.275f, frameBuf.AsSpan());
            Assert.Equal(countAfterCommit + 1, core.BufferedFrameCount, "Resumed recording appended 1 frame");
            Assert.Near(7.275f, core.NewestTimestamp, 1e-3f, "NewestTimestamp updated after resume");

            return $"committed@7.225s, truncated {commit.TruncatedFrameCount}f/{commit.TruncatedEventCount}e, avgSample={avgSampleMs:F4}ms";
        });
    }

    private static void FillSimulatedBodies(BodySample[] dst, float t)
    {
        for (int i = 0; i < dst.Length; i++)
        {
            int id = i + 1;
            ComputeExpectedKinematics(id, t, out var pos, out var vel, out var ang);
            var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (t * (0.3f + (id % 5) * 0.1f)) % (MathF.PI * 2f));
            dst[i] = new BodySample(id, pos, rot, vel, ang, false);
        }
    }

    private static void ComputeExpectedKinematics(int bodyId, float t, out Vector3 pos, out Vector3 linVel, out Vector3 angVel)
    {
        // Linear velocity & linear position (exact under Lerp) for clean analytical checks
        float vx = (bodyId % 11) - 5.0f;
        float vy = -1.5f - (bodyId % 7) * 0.25f;
        float vz = ((bodyId * 3) % 9) - 4.0f;

        pos = new Vector3(bodyId * 0.2f + vx * t, 25.0f + vy * t, (bodyId % 13) + vz * t);
        linVel = new Vector3(vx, vy - 0.1f * t, vz);
        angVel = new Vector3(0.1f, 0.3f + (bodyId % 5) * 0.1f, -0.05f);
    }

    private static BodySample FindBody(IReadOnlyList<BodySample> samples, int bodyId)
    {
        for (int i = 0; i < samples.Count; i++)
            if (samples[i].BodyId == bodyId)
                return samples[i];
        throw new AssertionException($"BodyId {bodyId} not found in sample list (count={samples.Count}).");
    }

    private static bool Contains(IReadOnlyList<int> list, int value)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i] == value)
                return true;
        return false;
    }
}
