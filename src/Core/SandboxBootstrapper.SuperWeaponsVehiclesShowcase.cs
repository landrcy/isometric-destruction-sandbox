using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Unhurried 36.0s (864 frames @ 24 fps, 1.0x real-time, zero forced rewind) showcase for:
///   - Breakable Reference-Replicated Voxel Vehicles (Red Sedan, Blue Pickup, Chrome/Red Fuel Tanker) with 45° diagonal wedge wheels
///   - Tool [C] Freeze Ray / Cryo Bomb (brittle CryoIce glass-like cascade shatter)
///   - Tool [M] Guided Cruise Missile &amp; 3-Missile Carpet Airstrike (+ Fuel Tanker chain fireball)
///   - Tool [I] Orbital Ion Cannon (sky-to-ground beam vaporization + sweep through Hero Building &amp; Steel)
/// Triggered via <c>--record-video-superweapons=&lt;dir&gt;</c> with optional <c>--superweapons-chapter=&lt;1..3&gt;</c>.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int SuperWeaponsChapter1Frames = 288; // 12.0s: Vehicles Close-Up Gallery + Cryo Freeze & Glass Shatter
    private const int SuperWeaponsChapter2Frames = 288; // 12.0s: Guided Missile (Walls/Minis) + Carpet Airstrike on Pickup & Fuel Tanker
    private const int SuperWeaponsChapter3Frames = 288; // 12.0s: Orbital Ion Cannon on Hero Building & Steel + Calm Aftermath Orbit
    private const int VideoSuperWeaponsTotalFrames =
        SuperWeaponsChapter1Frames + SuperWeaponsChapter2Frames + SuperWeaponsChapter3Frames;

    private bool _videoSuperWeaponsMode;
    private int _videoSuperWeaponsChapter; // 0 = full 3-chapter run, 1..3 = single chapter

    private static readonly Vector3 ShowcaseSedanPos = new(-10.5f, 0f, 21.5f);
    private static readonly Vector3 ShowcasePickupPos = new(-2.5f, 0f, 21.5f);
    private static readonly Vector3 ShowcaseTankerPos = new(9.5f, 0f, 21.5f);

    private static int GetSuperWeaponsChapterFrameCount(int chapter) => chapter switch
    {
        1 => SuperWeaponsChapter1Frames,
        2 => SuperWeaponsChapter2Frames,
        3 => SuperWeaponsChapter3Frames,
        _ => VideoSuperWeaponsTotalFrames
    };

    private void InitializeSuperWeaponsVehiclesShowcase(SandboxServices services)
    {
        InitializeSingleWeaponShowcaseArena(services, ToolKind.CryoFreeze);

        // Stamp all 3 reference-replicated breakable voxel vehicles along the foreground showcase boulevard!
        if (services.Structural is IVoxelSandboxEngine voxelEngine)
        {
            voxelEngine.StampVoxelVehicle("sedan", ShowcaseSedanPos, yawDeg: 0f, spawnEmbeddedFuelCores: true);
            voxelEngine.StampVoxelVehicle("pickup", ShowcasePickupPos, yawDeg: 0f, spawnEmbeddedFuelCores: true);
            voxelEngine.StampVoxelVehicle("tanker", ShowcaseTankerPos, yawDeg: 0f, spawnEmbeddedFuelCores: true);
        }
    }

    private (int Chapter, int LocalFrame) ResolveSuperWeaponsChapterFrame(int f)
    {
        if (_videoSuperWeaponsChapter is >= 1 and <= 3)
            return (_videoSuperWeaponsChapter, f);

        if (f < SuperWeaponsChapter1Frames)
            return (1, f);
        f -= SuperWeaponsChapter1Frames;
        if (f < SuperWeaponsChapter2Frames)
            return (2, f);
        f -= SuperWeaponsChapter2Frames;
        return (3, f);
    }

    private void StepSuperWeaponsVideoTimeline(SandboxServices services, int f)
    {
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        if (layout == null) return;

        var (chapter, lf) = ResolveSuperWeaponsChapterFrame(f);
        if (chapter == 1)
            StepSuperWeaponsChapter1VehiclesAndCryo(services, layout, lf);
        else if (chapter == 2)
            StepSuperWeaponsChapter2MissilesAndTanker(services, layout, lf);
        else
            StepSuperWeaponsChapter3OrbitalIon(services, layout, lf);
    }

    // -------------------------------------------------------------------------
    // Chapter 1 (288f = 12.0s): Reference-Replicated Voxel Vehicles Close-Up + [C] Cryo Freeze & Glass Shatter
    // -------------------------------------------------------------------------
    private void StepSuperWeaponsChapter1VehiclesAndCryo(
        SandboxServices services,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        CryoFreezeTool? cryo = ToolController.Instance?.CryoFreeze;
        if (cryo == null) return;

        // 0..35 (1.5s): Wide overview showing all 3 vehicles in front of the 5-Wall/5-Mini/Hero Arena + 2-row 13-weapon HUD
        if (lf <= 35)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.CryoFreeze);
                cryo.ClearActiveState();
                SetShowcaseBanner(
                    "NEW ARSENAL & BREAKABLE VOXEL VEHICLES",
                    "Reference-Matched Sedan · Pickup · Fuel Tanker (45° Wedge Wheels)  ·  [I] Ion · [C] Cryo · [M] Missile");
            }
            float t = SmoothStep01(lf / 35.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(0.0f, -10.5f, t), 1.4f, Mathf.Lerp(16.0f, 21.5f, t)), Mathf.Lerp(38.0f, 11.0f, t));
            return;
        }

        // 36..119 (3.5s): Slow close-up gallery glide past Red Sedan -> Blue Pickup -> Chrome/Red Fuel Tanker Semi-Truck!
        if (lf <= 119)
        {
            if (lf == 36)
            {
                SetShowcaseBanner(
                    "BREAKABLE VOXEL VEHICLES · 45° DIAGONAL WEDGE WHEELS",
                    "Red Sport Sedan · Blue Crew-Cab Pickup · White/Red Chrome Fuel Tanker Semi-Truck");
            }
            float u = (lf - 36) / 83.0f;
            float camX;
            float ortho;
            if (u < 0.35f)
            {
                float k = SmoothStep01(u / 0.35f);
                camX = Mathf.Lerp(-10.5f, -2.5f, k);
                ortho = Mathf.Lerp(10.5f, 11.5f, k);
            }
            else
            {
                float k = SmoothStep01((u - 0.35f) / 0.65f);
                camX = Mathf.Lerp(-2.5f, 9.5f, k);
                ortho = Mathf.Lerp(11.5f, 15.5f, k);
            }
            services.Camera?.FocusOn(new Vector3(camX, 1.5f, 21.5f), ortho);
            return;
        }

        // 120..191 (3.0s): [C] Cryo Freeze Laser (like Plasma Saw!) sweeps Red Sedan & Brick Wall!
        if (lf <= 191)
        {
            if (lf == 120)
            {
                SetShowcaseBanner(
                    "TOOL [C] CRYO FREEZE LASER",
                    "Laser Straight to Your Mouse (Like Plasma Saw) · Freezes Whatever It Hits Into Glass-Brittle CryoIce");
            }
            float t = SmoothStep01((lf - 120) / 18.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(9.5f, -8.5f, t), 1.6f, Mathf.Lerp(21.5f, 18.5f, t)), Mathf.Lerp(15.5f, 18.0f, t));

            if (lf >= 132 && lf <= 172)
            {
                float u = (lf - 132) / 40.0f;
                Vector3 target = new Vector3(Mathf.Lerp(-12.2f, -8.4f, u), 0.9f, 21.5f);
                Vector3 beamOrigin = target + new Vector3(-2.4f, 3.2f, 3.4f);
                cryo.SetScriptedFreezeBeam(beamOrigin, target, wideBeam: true);
            }
            if (lf == 173)
            {
                cryo.StopScriptedFreezeBeam();
                Vector3 brickWall = ToGdVec(layout.BrickWallCenter);
                cryo.StartCryoLineSweep(
                    brickWall + new Vector3(-1.8f, 1.0f, 0.25f),
                    brickWall + new Vector3(1.8f, 1.0f, 0.25f),
                    Vector3.Forward,
                    radiusMeters: 1.35f);
            }
            return;
        }

        // 192..287 (4.0s): Gentle tap shatters the frozen CryoIce Sedan & frozen Brick Wall in connected glass cascades!
        if (lf == 192)
        {
            SetShowcaseBanner(
                "CRYO-ICE GLASS CASCADE SHATTER",
                "Frozen Steel, Paint & Brick Become Fragile CryoIce — One Light Impact Shatters Connected Waves");
        }
        if (lf == 202 && services.Structural is IVoxelSandboxEngine ve1)
        {
            ve1.ApplyGodHandShockwavePunch(ShowcaseSedanPos + new Vector3(-0.4f, 0.9f, 0.2f), Vector3.Back, Vector3.Forward, radiusMeters: 1.6f, punchForce: 110f);
        }
        if (lf == 224 && services.Structural is IVoxelSandboxEngine ve2)
        {
            Vector3 brickWall = ToGdVec(layout.BrickWallCenter);
            ve2.ApplyGodHandShockwavePunch(brickWall + new Vector3(0f, 1.0f, 0.2f), Vector3.Back, Vector3.Forward, radiusMeters: 1.8f, punchForce: 115f);
        }

        float calm = SmoothStep01((lf - 192) / 95.0f);
        services.Camera?.FocusOn(new Vector3(Mathf.Lerp(-8.5f, -5.2f, calm), 1.5f, Mathf.Lerp(18.5f, 18.0f, calm)), Mathf.Lerp(18.0f, 22.0f, calm));
    }

    // -------------------------------------------------------------------------
    // Chapter 2 (288f = 12.0s): [M] Guided Missile (Walls & Minis) + 4x Stronger Heavy Carpet Airstrike on Pickup & Fuel Tanker!
    // -------------------------------------------------------------------------
    private void StepSuperWeaponsChapter2MissilesAndTanker(
        SandboxServices services,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        GuidedMissileTool? missile = ToolController.Instance?.GuidedMissile;
        if (missile == null) return;

        // 0..107 (4.5s): Guided Cruise Missiles curving into Concrete & Steel Walls + Single-Material Mini-Structures
        if (lf <= 107)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.GuidedMissile);
                missile.ClearActiveState();
                SetShowcaseBanner(
                    "TOOL [M] GUIDED CRUISE MISSILE",
                    "Live Steerable Cruise Missiles Punching Through Concrete, Steel Walls & Mini-Structures");
            }

            Vector3 concreteWall = ToGdVec(layout.ConcreteWallCenter);
            Vector3 miniWood = ToGdVec(layout.MiniWoodCenter);
            Vector3 miniBrick = ToGdVec(layout.MiniBrickCenter);

            if (lf == 14)
                missile.LaunchGuidedMissile(concreteWall + new Vector3(0f, 1.0f, 0f), new Vector3(-0.7f, 0f, 0.7f));
            if (lf == 42)
                missile.LaunchGuidedMissile(miniBrick + new Vector3(0f, 1.1f, 0f), new Vector3(-0.8f, 0f, 0.6f));
            if (lf == 62)
                missile.LaunchGuidedMissile(miniWood + new Vector3(0f, 1.1f, 0f), new Vector3(-0.6f, 0f, 0.8f));

            float t = SmoothStep01(lf / 107.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(4.5f, 1.0f, t), 2.2f, Mathf.Lerp(13.0f, 7.0f, t)), Mathf.Lerp(26.0f, 29.0f, t));
            return;
        }

        // 108..287 (7.5s): 4x Stronger 3-Missile Heavy Carpet Airstrike onto Blue Pickup & Explosive Chrome Fuel Tanker Semi-Truck!
        if (lf == 108)
        {
            SetShowcaseBanner(
                "4× HEAVY CARPET AIRSTRIKE × FUEL TANKER",
                "Right-Click Unleashes 4× Stronger Bunker-Buster Salvo (3,520 kPa) -> Obliterates Vehicles & Concrete");
        }

        float pan = SmoothStep01((lf - 108) / 28.0f);
        services.Camera?.FocusOn(new Vector3(Mathf.Lerp(1.0f, 5.2f, pan), 1.8f, Mathf.Lerp(7.0f, 21.0f, pan)), Mathf.Lerp(29.0f, 23.5f, pan));

        if (lf == 128)
        {
            // Salvo sweeps right across Blue Pickup (-2.5) and Fuel Tanker (+9.5)!!
            missile.LaunchCarpetAirstrike(new Vector3(4.5f, 1.2f, 21.5f), new Vector3(1.0f, 0f, 0.0f));
        }
        if (lf == 148)
        {
            // Direct guided follow-up missile right onto the cylindrical stainless fuel tank center!
            missile.LaunchGuidedMissile(ShowcaseTankerPos + new Vector3(-1.0f, 1.6f, 0f), new Vector3(-0.6f, 0f, 0.8f));
        }

        if (lf >= 190)
        {
            float settle = SmoothStep01((lf - 190) / 97.0f);
            services.Camera?.FocusOn(new Vector3(Mathf.Lerp(5.2f, 6.2f, settle), 1.6f, 21.0f), Mathf.Lerp(23.5f, 26.5f, settle));
        }
    }

    // -------------------------------------------------------------------------
    // Chapter 3 (288f = 12.0s): [I] Orbital Ion Cannon on Hero Building & Steel + Calm Aftermath Orbit
    // -------------------------------------------------------------------------
    private void StepSuperWeaponsChapter3OrbitalIon(
        SandboxServices services,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        OrbitalIonTool? ion = ToolController.Instance?.OrbitalIon;
        if (ion == null) return;

        Vector3 heroCenter = ToGdVec(layout.HeroBuildingCenter);
        Vector3 miniSteel = ToGdVec(layout.MiniSteelCenter);

        // 0..143 (6.0s): Orbital Ion Cannon locks & sweeps straight through the 2-Story Multi-Material Hero Building!
        if (lf <= 143)
        {
            if (lf == 0)
            {
                services.SetTool(ToolKind.OrbitalIon);
                ion.ClearActiveState();
                SetShowcaseBanner(
                    "TOOL [I] ORBITAL ION CANNON",
                    "Sky-to-Ground Beam Charge & Sweep Vaporizing Roof, Concrete, Brick & Steel Straight to Bedrock");
            }

            if (lf == 12)
            {
                // Lock onto left bay of Hero Building & sweep cleanly across toward right bay!
                ion.TriggerOrbitalStrikeAt(
                    new Vector3(heroCenter.X - 2.6f, 0f, heroCenter.Z + 0.5f),
                    new Vector3(heroCenter.X + 2.8f, 0f, heroCenter.Z - 0.3f));
            }

            float t = SmoothStep01(lf / 143.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(heroCenter.X - 1.0f, heroCenter.X + 1.0f, t), 3.0f, heroCenter.Z + 0.5f),
                Mathf.Lerp(24.0f, 27.5f, t));
            return;
        }

        // 144..287 (6.0s): Second Orbital Ion strike punches straight through the Pure Steel Mini-Structure + Calm Final Overview!
        if (lf == 144)
        {
            SetShowcaseBanner(
                "ORBITAL ION × PURE STRUCTURAL STEEL",
                "Melts Unbreakable Steel Beams Instantly · Calm Full-Arena Aftermath");
            ion.TriggerOrbitalStrikeAt(new Vector3(miniSteel.X, 0f, miniSteel.Z));
        }

        if (lf <= 215)
        {
            float t = SmoothStep01((lf - 144) / 36.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(heroCenter.X + 1.0f, miniSteel.X - 1.5f, t), 2.2f, Mathf.Lerp(heroCenter.Z + 0.5f, miniSteel.Z + 1.0f, t)),
                Mathf.Lerp(27.5f, 22.0f, t));
        }
        else
        {
            float pull = SmoothStep01((lf - 215) / 72.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(miniSteel.X - 1.5f, 1.5f, pull), 2.2f, Mathf.Lerp(miniSteel.Z + 1.0f, 6.0f, pull)),
                Mathf.Lerp(22.0f, 44.0f, pull));
        }
    }
}
