using System;
using System.Collections.Generic;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Core;

public enum RewindEventKind
{
    PiecePlaced = 0,
    PieceRemoved = 1,
    PieceFractured = 2,
    IslandDetached = 3,
    PropSpawned = 4,
    PropExploded = 5,
    FireIgnited = 6,
    FireExtinguished = 7
}

public interface IStructuralEngine
{
    int PlacePiece(GridPos pos, int rotY, string pieceId, string materialId, bool runStressCheck = true);
    bool RemovePiece(int nodeId, bool runStressCheck = true);
    bool RemovePieceAt(GridPos pos, bool runStressCheck = true);
    StabilityPreviewState PreviewPlacement(GridPos pos, int rotY, string pieceId, string materialId, out float loadRatio);
    bool TryGetNodeAt(GridPos pos, out int nodeId);
    bool TryGetNodeInfo(int nodeId, out GridPos pos, out int rotY, out string pieceId, out string materialId, out float loadRatio);
    int FindNearestNode(Vector3 worldPos, float maxDistMeters);
    float GetPieceRipThreshold(int nodeId);
    bool RipPiece(int nodeId, Vector3 pullImpulse);
    void ApplyDamage(int nodeId, float damage, Vector3 impactPos, Vector3 impactImpulse);
    int ApplyDamageToDebrisAt(Vector3 worldPos, float radius, float damage, float impulseForce, bool allowInstantPulverize = false);
    bool ApplyDamageToShardBody(Node hitBody, Vector3 hitWorldPos, float damage, float impulseForce);
    void ApplyBlast(BlastEvent blast);
    void ApplyFluidImpulseAt(Vector3 worldPos, Vector3 velocity, float strength);
    void SetNodeThermalVisuals(int nodeId, float charAmount, float sootAmount, float wetness);
    void UpdateStressOverlay(bool enabled);
    void RefreshMaterialVisuals();
    BlueprintDocument ExportToBlueprint(string name, string type);
    void StampBlueprint(BlueprintDocument doc, GridPos originOffset, int rotY = 0, bool clearFirst = false);
    void ClearAll(bool clearRubble = true);
    void ClearTinyShards();
    void ApplyQualityPreset(QualityPreset preset, bool governorThrottled);
    void GetOccupancyGrid(byte[] dst, int sizeX, int sizeY, int sizeZ, Vector3 origin, float cellSize);
    bool OccupancyDirty { get; set; }
    int StaticPieceCount { get; }
    int ActiveShardCount { get; }
    int StaticRubbleCount { get; }
    int ActivePulverizedCount { get; }
    IEnumerable<int> GetAllActiveNodeIds();
}

/// <summary>
/// Extended runtime contract for the Teardown-style 0.125m micro-voxel destruction engine.
/// Enables kinetic Metal Anvil penetration, continuous static resting weight/pressure registration,
/// voxel-by-voxel fire ignition, and brick-mortar / internal-fracture telemetry.
/// </summary>
public interface IVoxelSandboxEngine : IStructuralEngine
{
    bool ApplyAnvilPenetration(
        Vector3 footCenterWorld,
        Vector3 halfExtentsMeters,
        float massKg,
        float downwardSpeedMps,
        out float remainingDownwardSpeedMps,
        out int voxelsBroken);

    void RegisterExternalWeightLoad(Vector3 worldCenter, float footprintRadiusMeters, float weightNewtons);
    void IgniteVoxelsAt(Vector3 worldPos, float radiusMeters, float heatIntensity);
    void StampVoxelShowcaseCity();

    /// <summary>Stamps any of the 4 playable preset maps (StudioCity, ForestValley, GlassSkyscraper, StoneCastle).</summary>
    DestructionSandbox.Voxel.PresetMapLayout StampPresetMap(DestructionSandbox.Voxel.SandboxMapKind map);
    DestructionSandbox.Voxel.SandboxMapKind ActiveMap { get; }

    /// <summary>Stamps the dedicated studio Weapon Test Range (all 5 wall materials, anvil bays, composite wall) + intact Brick Warehouse.</summary>
    DestructionSandbox.Voxel.WeaponShowcaseLayout StampVoxelWeaponShowcaseArena();

    /// <summary>Stamps the standardized Single-Weapon Test Range: all 5 walls, all 5 single-material mini-structures, and a full 2-story multi-material Hero Building.</summary>
    DestructionSandbox.Voxel.SingleWeaponShowcaseLayout StampVoxelSingleWeaponShowcaseArena();

    /// <summary>Samples the static voxel at a raycast surface point for God Hand hover/tension-rip.</summary>
    bool TrySampleStaticVoxelAt(Vector3 worldPos, Vector3 surfaceNormal, out string materialId, out Vector3 voxelWorldCenter, out float ripThreshold);

    /// <summary>Rips a cohesive chunk out of a static building and returns the newly spawned dynamic RigidBody3D to carry immediately.</summary>
    RigidBody3D? RipVoxelClusterAt(Vector3 anchorWorld, Vector3 surfaceNormal, Vector3 pullImpulse, float radiusMeters = 1.05f);

    /// <summary>Delivers a directional empty-handed God Hand telekinetic shockwave punch (zero fire, cascades connected glass).</summary>
    int ApplyGodHandShockwavePunch(Vector3 worldPos, Vector3 surfaceNormal, Vector3 punchDir, float radiusMeters = 2.6f, float punchForce = 185f);

    /// <summary>Applies kinetic collision impact from a flung/swung heavy body slamming into a static voxel wall or window.</summary>
    bool ApplyThrownBodyImpact(Vector3 worldPos, Vector3 impactNormal, float massKg, float impactSpeedMps);

    /// <summary>WorldBox-style Antimatter total erasure: unconditionally deletes all static voxels, burning voxels, and dynamic islands inside radiusMeters with zero rubble and 100% lossless rewind.</summary>
    int ApplyAntimatterAnnihilation(Vector3 worldOrigin, float radiusMeters, bool solveConnectivity = true);

    /// <summary>Applies Antimatter collapse gravitational suction to weak/medium dynamic voxel islands (and rips random non-strong outer clumps inward) while eating any island touching eatRadiusMeters.</summary>
    int ApplyAntimatterGravityPull(
        Vector3 worldOrigin,
        float eatRadiusMeters,
        float pullRadiusMeters,
        float pullStrength,
        float dt,
        bool detachRimNow,
        float rimInnerRadiusMeters,
        float rimOuterRadiusMeters = 0f,
        int maxRimClusters = 7,
        int randomSeed = 0);

    /// <summary>Surgical superheated Plasma Saw cut along a 3D blade segment (material-calibrated thermal ablation, scorches edges, ignites wood, cascades glass, severs steel, lossless rewind).</summary>
    int ApplyPlasmaSawCut(
        Vector3 segmentStart,
        Vector3 segmentEnd,
        float kerfRadiusMeters,
        float plasmaEnergy,
        out DestructionSandbox.Voxel.VoxelMaterial dominantMaterial,
        out int damagedSurvivingVoxels,
        bool solveConnectivityNow = true);

    /// <summary>Flash-freezes solid voxels inside radiusMeters into brittle CryoIce that shatters like glass, extinguishing fire.</summary>
    int ApplyCryoFreeze(Vector3 worldCenter, float radiusMeters, out int extinguishedCount);

    /// <summary>Fires a vertical sky-to-ground Orbital Ion Cannon column vaporizing every material (including steel &amp; concrete) down to bedrock.</summary>
    int ApplyOrbitalIonStrike(Vector3 targetGroundPos, float coreRadiusMeters, bool solveConnectivityNow = true);

    /// <summary>Stamps a 100% breakable reference-replicated voxel vehicle ("sedan", "pickup", or "tanker") with 45° diagonal wedge wheels and returns embedded explosive fuel-core positions (for fuel tanker).</summary>
    int StampVoxelVehicle(string vehicleKind, Vector3 worldPos, float yawDeg, bool spawnEmbeddedFuelCores = true);

    /// <summary>Pure-kinetic zero-smoke Shockwave Grenade pulse: shatters glass, breaks structures cleanly with zero smoke/fire/soot, and flings every fractured &amp; existing dynamic chunk rapidly outward.</summary>
    int ApplyShockwaveImpulse(
        Vector3 worldOrigin,
        float breakRadiusMeters,
        float pressureKpa,
        float forceRadiusMeters,
        float peakLaunchSpeedMps,
        out int pushedDynamicBodies);

    /// <summary>Nuclear Ground-Zero core vaporization: vaporizes every voxel inside vaporizeRadiusMeters into incandescent ash &amp; flags detached chunks for nuclear decay-fade into dust.</summary>
    int ApplyNuclearCoreDetonation(Vector3 worldOrigin, float vaporizeRadiusMeters, out int decayingChunks);

    /// <summary>Progressive supersonic Mach-stem shockwave ring: shatters structures, ignites exposed wood, pushes chunks outward, and flags debris inside decayRadiusMeters to fade away into drifting dust.</summary>
    int ApplyNuclearShockwaveBand(
        Vector3 worldOrigin,
        float innerRadiusMeters,
        float outerRadiusMeters,
        float peakPressureKpa,
        float decayRadiusMeters,
        out int decayingChunks);

    /// <summary>Progressive thermal ash erosion on exposed ruined voxel edges inside maxRadiusMeters, dissolving voxels directly into drifting glowing ash &amp; dust.</summary>
    int ApplyNuclearThermalErosionTick(Vector3 worldOrigin, float maxRadiusMeters, int maxVoxelsToErode, int randomSeed);

    /// <summary>Supersonic horizontal Mach-stem blast wind that shears roofs and upper stories off nearby houses and sends them flying sideways away from Ground Zero.</summary>
    int ApplyNuclearBlastWindRoofShear(Vector3 worldOrigin, float innerRadiusMeters, float outerRadiusMeters, out int blownRoofClusters);

    /// <summary>Opens/widens a jagged 0.125m voxel seismic fault ravine through terrain and buildings, saving carved terrain voxels for restoration on close.</summary>
    int ApplyEarthquakeRavineCarve(
        Vector3 center,
        Vector3 faultDir,
        float halfLenMeters,
        float currentMaxHalfWidthMeters,
        float seed,
        System.Collections.Generic.Dictionary<DestructionSandbox.Voxel.VoxelCoord, DestructionSandbox.Voxel.VoxelCell> savedTerrainCells,
        out int detachedClusters);

    /// <summary>Progressively closes the earthquake ravine, restoring saved terrain voxels from edges inward and pinching/crushing trapped underground chunks.</summary>
    int ApplyEarthquakeRavineClose(
        Vector3 center,
        Vector3 faultDir,
        float halfLenMeters,
        float currentMaxHalfWidthMeters,
        float seed,
        System.Collections.Generic.Dictionary<DestructionSandbox.Voxel.VoxelCoord, DestructionSandbox.Voxel.VoxelCell> savedTerrainCells,
        float closeProgress,
        out int crushedIslands);

    /// <summary>Steps a Lift (anti-gravity) or Crush (hyper-gravity) Gravity Well over dynamic voxel islands and optionally shears/crushes standing structures.</summary>
    int ApplyGravityWellTick(
        Vector3 wellCenter,
        float radiusMeters,
        bool isCrushMode,
        float dt,
        bool pulseStructureNow,
        int pulseSeed,
        out int affectedIslands);

    /// <summary>Direct heavy demolition Sledgehammer strike: material-accurate brick/wood/glass/concrete impact with directional knockback and sparks.</summary>
    int ApplySledgehammerStrike(
        Vector3 hitPos,
        Vector3 swingDir,
        bool isHeavyStrike,
        out DestructionSandbox.Voxel.VoxelMaterial hitMaterial,
        out int brokenClusters);

    /// <summary>Returns true if the static voxel at worldPos is currently solid (used by attached C4 charges).</summary>
    bool IsStaticVoxelSolidAt(Vector3 worldPos);

    /// <summary>Fast 3D DDA raycast against static voxels for multi-spigot laser beams.</summary>
    bool TryRaycastStaticVoxel(
        Vector3 origin,
        Vector3 direction,
        float maxDistanceMeters,
        out Vector3 hitPos,
        out Vector3 hitNormal,
        out DestructionSandbox.Voxel.VoxelMaterial hitMaterial);

    /// <summary>Finds the closest active dynamic VoxelIslandBody within maxDistanceMeters of worldPos, if any.</summary>
    RigidBody3D? FindNearestDynamicIsland(Vector3 worldPos, float maxDistanceMeters = 0.85f);

    /// <summary>Detects whether a cursor raycast hit a drivable voxel car/truck (static stamped or already-dynamic).</summary>
    bool TryDetectVehicleAt(
        Vector3 worldPos,
        Vector3 surfaceNormal,
        Node? collider,
        out VoxelVehicleKind kind,
        out Vector3 vehicleCenter,
        out float highlightRadius);

    /// <summary>Promotes a clicked static voxel vehicle into a live drivable VoxelIslandBody (or returns an existing dynamic vehicle).</summary>
    RigidBody3D? TryAcquireDrivableVehicle(
        Vector3 worldPos,
        Vector3 surfaceNormal,
        Node? collider,
        out VoxelVehicleKind kind);

    /// <summary>Applies kinetic front-bumper ramming impact from a driving voxel vehicle smashing into static voxel structures.</summary>
    int ApplyVehicleRamImpact(
        Vector3 bumperWorldPos,
        Vector3 driveForward,
        float vehicleMassKg,
        float speedMps,
        VoxelVehicleKind kind,
        out float speedLossFraction);

    /// <summary>Stamps any 100% voxel Place Mode item (static structure, dynamic physics voxel block, drivable vehicle, or voxel prop).</summary>
    int StampPlaceableVoxelItem(
        PlaceableItemKind kind,
        DestructionSandbox.Voxel.VoxelMaterial material,
        Vector3 worldBasePos,
        int rotY,
        bool asDynamic,
        out RigidBody3D? spawnedBody);

    /// <summary>Stamps a 100% breakable StructuralSteel micro-voxel weld strut physically fusing two static voxel points.</summary>
    int StampVoxelWeldBridge(Vector3 pointA, Vector3 pointB);

    /// <summary>Erases a compact box of static voxels around worldCenter (Place Mode right-click undo/remove) with lossless rewind.</summary>
    int EraseStaticVoxelBox(Vector3 worldCenter, float halfExtentMeters = 0.55f);

    /// <summary>Applies a live Voxel Sculpting brush (Add, Carve, or Paint) in-place with 100% lossless rewind &amp; connectivity update.</summary>
    int ApplySculptBrush(Vector3 worldCenter, float radiusMeters, SculptBrushMode mode, DestructionSandbox.Voxel.VoxelMaterial material);

    int TotalSolidVoxels { get; }
    int ActiveVoxelIslandCount { get; }
    int WholeBricksPoppedCount { get; }
    int InternalBrickFracturesCount { get; }
    int AnvilPenetrationsCount { get; }
    int BurningVoxelCount { get; }
    int GlassCascadeShattersCount { get; }
}

public interface IFluidWaterEngine
{
    void EmitHoseStream(Vector3 origin, Vector3 velocity, int count);
    void EmitFloodBurst(Vector3 origin, int count, float radius);
    void ApplyBlastImpulse(BlastEvent blast);
    void BeginRewindEvaporation();
    void ClearAllWater();
    void ApplyQualityPreset(QualityPreset preset, bool governorThrottled);
    void ApplyElementalConfig(ElementalConfig cfg, WaterToolConfig toolCfg);
    int ActiveParticleCount { get; }
}

public interface IElementalFireEngine
{
    void IgniteAt(Vector3 worldPos, float radius, float heatAmount);
    void IgniteNode(int nodeId, float heatAmount = 1.0f);
    void SpawnBurningFuelPuddle(Vector3 worldPos, float radius, float durationSec);
    void SpawnSpreadingFuelPuddle(Vector3 worldPos, float initialRadius, float targetRadius, float spreadDurationSec, float durationSec, Vector3? surfaceNormal = null);
    void SpawnMolotovLiquidSplash(Vector3 impactPos, Vector3 impactNormal, Vector3 impactVelocity, int blobCount = 56);
    void ApplyWaterCooling(Vector3 worldPos, float radius, float coolingStrength);
    void SpawnSteamBurst(Vector3 worldPos, float intensity);
    void InjectExplosionVolume(Vector3 worldPos, float radius, float temperature, float fuel, float radialVelocity);
    void SpawnExplosionBoom(Vector3 worldPos, float radius, float impulse);
    void SpawnDustPlume(Vector3 worldPos, float radius, float intensity, Color dustTint);
    void SpawnFractureDustParticles(Vector3 worldPos, Vector3 normal, Color dustTint, int count, float spreadRadius = 0.24f, float speedScale = 1.0f);
    void InjectPulverizeDust(Vector3 worldPos, float radius, string materialId, float intensity = 1.0f);
    void SpawnGroundScorch(Vector3 worldPos, float radius);
    void ClearSphere(Vector3 worldPos, float radius);
    void ExtinguishAll();
    void ApplyQualityPreset(QualityPreset preset, bool governorThrottled);
    void ApplyElementalConfig(ElementalConfig cfg);
    Vector3 CurrentWind { get; }
    int BurningNodeCount { get; }
}

public interface ITimeRewindEngine
{
    bool IsRewinding { get; }
    int BufferedFrameCount { get; }
    float BufferedSeconds { get; }
    void SetRewindHeld(bool held);
    void RegisterTrackedBody(int bodyId, RigidBody3D body, string kindTag);
    void UnregisterTrackedBody(int bodyId);
    void RecordDiscreteEvent(RewindEventKind kind, int targetId, string payloadJson);
    void ParkVoidBody(int bodyId, RigidBody3D body);
    void ClearHistory();
}

public interface IAudioEngine
{
    bool IsMuted { get; }
    void SetMuted(bool muted);
    bool ToggleMuted();
    void PlayImpact(ImpactAudioEvent evt);
    void PlayBlast(Vector3 worldPos, float radius);
    void PlayUiClick(float pitch = 1.0f);
    void PlayBuildSnap(bool overloaded);
    void PlayC4Beep(Vector3 worldPos);
    void PlayFuelSkitter(Vector3 worldPos);
    void PlayWeldArc(Vector3 worldPos);
    void PlaySpringTwang(Vector3 worldPos, float tension01);
    void PlayPistonActuate(Vector3 worldPos, bool extending);
    void PlayBalloonPop(Vector3 worldPos);
    void PlaySculptPulse(Vector3 worldPos, SculptBrushMode mode);
    void PlayFreezeToggle(bool frozen);
    void SetContraptionAmbience(float thrusterIntensity01, float motorIntensity01);
    void SetGodHandTension(float normalizedTension, Vector3 worldPos);
    void UpdateContinuousMix(int burningNodes, int activeWaterParticles, float steamActivity, bool isRewinding, float timeScale);
}

public interface IPropManager
{
    Node3D SpawnProp(string propId, Vector3 worldPos, float rotDeg = 0f);
    void ApplyBlastToProps(BlastEvent blast);
    void ApplyHeatToProps(Vector3 worldPos, float radius, float heat);
    int AnnihilatePropsInRadius(Vector3 worldPos, float radius);
    int ApplyAntimatterGravityPullToProps(Vector3 worldPos, float eatRadius, float pullRadius, float pullStrength, float dt);
    List<BlueprintPropEntry> ExportProps();
    void ClearProps();
}

public interface ICameraController
{
    Camera3D Camera { get; }
    void AddTrauma(float amount);
    void TriggerHitstop(float durationSec);
    void SetSliceLayer(int layerY);
    int ActiveSliceLayer { get; }
    int YawStep { get; }
    CameraLensMode LensMode { get; }
    bool IsThirdPersonFollowActive { get; }
    void SetLensMode(CameraLensMode mode);
    void SetVehiclePiloting(bool piloting);
    void SetThirdPersonFollowPose(Vector3 camPos, Vector3 lookTarget, float dt);
    void ClearThirdPersonFollow();
    void ResetView();
    void FocusOn(Vector3 worldPos, float orthoSize);
}

public interface IBuildController
{
    void SetPreviewBlueprint(BlueprintDocument? doc);
    void RefreshMaterials();
}

public interface ITestbedPlate
{
    int SizeMeters { get; }
    void SetPlateSize(int sizeMeters);
    void SetWindIndicator(Vector3 windVec);
    void SetLightingMood(LightingPresetKind preset);
    void SpawnDigitizeEffect(Vector3 worldPos, float scale = 1.0f);
    void SetSeismicRavineCutout(Vector3 center, Vector3 faultDir, float halfLen, float halfWidth, float seed, bool active);
}
