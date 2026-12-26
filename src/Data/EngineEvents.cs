using System;
using System.Numerics;

namespace DestructionSandbox.Data;

/// <summary>
/// Godot-independent 3D integer grid coordinate so pure C# engines and unit tests
/// share identical math without depending on Godot runtime initialization.
/// </summary>
public readonly record struct GridPos(int X, int Y, int Z)
{
    public static readonly GridPos[] CardinalNeighbors =
    [
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1)
    ];

    public static GridPos operator +(GridPos a, GridPos b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static GridPos operator -(GridPos a, GridPos b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public Vector3 ToWorldCenter(float gridSizeMeters = 2.0f) =>
        new(X * gridSizeMeters, Y * gridSizeMeters + gridSizeMeters * 0.5f, Z * gridSizeMeters);

    public Vector3 ToWorldBase(float gridSizeMeters = 2.0f) =>
        new(X * gridSizeMeters, Y * gridSizeMeters, Z * gridSizeMeters);

    public static GridPos FromWorld(Vector3 world, float gridSizeMeters = 2.0f) =>
        new(
            (int)MathF.Round(world.X / gridSizeMeters),
            Math.Max(0, (int)MathF.Floor(world.Y / gridSizeMeters)),
            (int)MathF.Round(world.Z / gridSizeMeters)
        );
}

public readonly record struct BlastEvent(
    Vector3 WorldOrigin,
    float Radius,
    float Impulse,
    float StructuralDamage,
    float FireSplashRadius
);

public readonly record struct ImpactAudioEvent(
    string AudioBankId,
    Vector3 WorldPos,
    float ImpulseEnergy,
    bool IsShatter
);

public readonly record struct StructuralBreakEvent(
    int NodeId,
    GridPos GridPos,
    int RotY,
    string PieceId,
    string MaterialId,
    Vector3 BreakImpulse,
    bool ShatterImmediately
);

public readonly record struct IslandDetachEvent(
    int[] NodeIds,
    GridPos[] Positions,
    int[] Rotations,
    string[] PieceIds,
    string[] MaterialIds,
    Vector3 InitialImpulse
);

public readonly record struct FireStateDelta(
    int NodeId,
    float Heat,
    float CharAmount,
    float SootAmount,
    float Wetness,
    bool IsBurning
);

public readonly record struct TelemetrySnapshot(
    float Fps,
    float FrameTimeMs,
    int StaticPieces,
    int ActiveShards,
    int StaticRubble,
    int ActiveWaterParticles,
    int BurningNodes,
    int RewindFramesBuffered,
    QualityTier ActiveTier,
    bool GovernorThrottling
);
