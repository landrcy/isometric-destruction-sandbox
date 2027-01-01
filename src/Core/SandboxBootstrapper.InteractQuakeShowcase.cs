using System;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.Core;

/// <summary>
/// Dedicated 24.0s (576 frames @ 24 fps, 2 parallel chapters of 288f = 12.0s each) showcase verifying:
///   - Chapter 1 (288f = 12.0s): ALL 4 DETAILED 100%-VOXEL CONTRAPTIONS IN ACTION —
///     1. Rocket Thrusters: 2 voxel rocket pods bolted onto a Red Sport Sedan igniting roaring voxel flames &amp; rocketing through Glass &amp; Wood walls!
///     2. Spinning Motor / Axle: Ribbed cobalt/copper voxel electric motor spinning a 3.5m StructuralSteel demolition blade slicing straight into a Brick Wall!
///     3. Hydraulic Piston: Industrial yellow/steel hydraulic cylinder extending a chrome voxel ram to launch a Blue Pickup &amp; Explosive Barrel!
///     4. Elastic Bungee / Spring: 42-segment safety-orange &amp; dark-steel helical voxel coil spring slingshotting a heavy Steel Cube into the Brick Mini-House!
///   - Chapter 2 (288f = 12.0s): LIVE VOXEL SCULPTING, MATERIAL PAINTING &amp; FREEZE TIME MID-EXPLOSION ORBIT —
///     1. Sculpt ADD (Wood voxel arch), CARVE (clean tunnel through Concrete Wall), and PAINT (Brick Mini-House facade -> sparkling translucent Glass)!
///     2. Trigger peak explosive fireball &amp; flying brick chunks -> FREEZE TIME (icy-cyan TIME FROZEN HUD banner) ->
///        smoothly orbit camera around the 100%-frozen explosion while placing &amp; thrustering a Red Sedan mid-freeze ->
///        UNFREEZE and watch everything resume crashing down!
/// Triggered via <c>--record-video-interact-quake=&lt;dir&gt;</c> with optional <c>--iq-chapter=&lt;1..2&gt;</c>.
/// </summary>
public partial class SandboxBootstrapper
{
    private const int IqChapter1Frames = 288; // 12.0s: All 4 Voxel Contraptions (Thruster, Motor, Piston, Spring)
    private const int IqChapter2Frames = 288; // 12.0s: Live Voxel Sculpting/Painting + Freeze Time Mid-Explosion Orbit
    private const int VideoIqTotalFrames = IqChapter1Frames + IqChapter2Frames;

    private bool _videoInteractQuakeMode;
    private int _videoIqChapter;

    private RigidBody3D? _scRocketSedan;
    private RigidBody3D? _scPistonPickup;
    private RigidBody3D? _scSpringCube;
    private RigidBody3D? _scFreezeSedan;

    private static int GetIqChapterFrameCount(int chapter) => chapter switch
    {
        1 => IqChapter1Frames,
        2 => IqChapter2Frames,
        _ => VideoIqTotalFrames
    };

    private (int Chapter, int LocalFrame) ResolveIqChapterFrame(int f)
    {
        if (_videoIqChapter is >= 1 and <= 2)
            return (_videoIqChapter, f);

        if (f < IqChapter1Frames) return (1, f);
        return (2, f - IqChapter1Frames);
    }

    private void InitializeInteractQuakeShowcase(SandboxServices services)
    {
        _scRocketSedan = null;
        _scPistonPickup = null;
        _scSpringCube = null;
        _scFreezeSedan = null;

        ToolKind initialTool = _videoIqChapter == 2 ? ToolKind.Sculpt : ToolKind.Thruster;
        InitializeSingleWeaponShowcaseArena(services, initialTool);
    }

    private void StepInteractQuakeVideoTimeline(SandboxServices services, int f)
    {
        SingleWeaponShowcaseLayout? layout = _singleWeaponLayout;
        ToolController? tc = ToolController.Instance;
        if (layout == null || tc == null)
            return;

        var (chapter, lf) = ResolveIqChapterFrame(f);
        if (chapter == 1)
            StepIqChapter1AllContraptions(services, tc, layout, lf);
        else
            StepIqChapter2SculptAndFreezeTime(services, tc, layout, lf);
    }

    // =========================================================================
    // Chapter 1: All 4 Detailed 100%-Voxel Contraptions in Action!
    // =========================================================================
    private void StepIqChapter1AllContraptions(
        SandboxServices services,
        ToolController tc,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        if (voxel == null) return;

        float laneZ = layout.GlassWallCenter.Z + 8.0f;
        Vector3 rocketSedanBase = new(layout.WoodWallCenter.X, 0f, laneZ);
        Vector3 motorMountPos = new(layout.BrickWallCenter.X - 0.1f, 1.45f, layout.BrickWallCenter.Z + 1.35f);
        Vector3 pickupBase = new(layout.ConcreteWallCenter.X, 0f, laneZ - 0.8f);
        Vector3 pistonBase = new(layout.ConcreteWallCenter.X, 0.72f, laneZ + 2.35f);
        Vector3 springWallAnchor = ToGdVec(layout.MiniBrickCenter) + new Vector3(0f, 1.55f, 1.65f);
        Vector3 springCubeStart = ToGdVec(layout.MiniBrickCenter) + new Vector3(0f, 0.60f, 7.20f);

        // --- BEAT 1 (0..76): ROCKET THRUSTERS ON RED SEDAN ---
        if (lf == 0)
        {
            services.SetPaused(false);
            services.SetTool(ToolKind.Thruster);
            services.SetStressOverlay(false, showToast: false);
            tc.ClearAllToolState();
            tc.Interact.ExitVehicle(showToast: false);

            // Place a 100% Voxel Red Sport Sedan aimed straight at the Wood Wall (-Z, rotY=3)
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.Sedan, VoxelMaterial.StructuralSteel, rocketSedanBase, rotY: 3, asDynamic: true, out _scRocketSedan);
            SetShowcaseBanner(
                "CONTRAPTION #1 · 100% VOXEL ROCKET THRUSTERS!",
                "Twin Voxel Rocket Pods Bolted to the Red Sedan — Igniting Roaring Voxel Flames!");
        }

        if (lf == 14 && _scRocketSedan != null && GodotObject.IsInstanceValid(_scRocketSedan))
        {
            // Mount twin voxel rocket thrusters on rear left & rear right bumper facing +Z (pushes Sedan -Z!)
            tc.Thruster.ScriptedAttachThruster(
                _scRocketSedan.GlobalPosition + new Vector3(-0.56f, 0.25f, 1.85f),
                Vector3.Back,
                _scRocketSedan,
                forceNewtons: 38_000f);
            tc.Thruster.ScriptedAttachThruster(
                _scRocketSedan.GlobalPosition + new Vector3( 0.56f, 0.25f, 1.85f),
                Vector3.Back,
                _scRocketSedan,
                forceNewtons: 38_000f);
        }

        if (lf == 26)
        {
            tc.Thruster.SetAllThrustersFiring(true, showToast: false);
        }

        // --- BEAT 2 (76..148): SPINNING MOTOR + 3.5m STEEL DEMOLITION BLADE ---
        if (lf == 76)
        {
            tc.Thruster.SetAllThrustersFiring(false, showToast: false);
            services.SetTool(ToolKind.Motor);
            // Stamp a 1.0m grounded Concrete Cube pedestal right in front of the Brick Wall so the motor sits cleanly ON TOP!
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.Cube, VoxelMaterial.Concrete, new Vector3(motorMountPos.X, 0f, motorMountPos.Z), rotY: 0, asDynamic: false, out _);
            SetShowcaseBanner(
                "CONTRAPTION #2 · 100% VOXEL SPINNING MOTOR & BLADE!",
                "Ribbed Cobalt/Copper Voxel Motor Spinning a 3.5m Steel Demolition Blade Through Brick!");
        }

        if (lf == 84)
        {
            tc.Motor.ScriptedCreateMotorWithBlade(
                new Vector3(motorMountPos.X, 1.06f, motorMountPos.Z),
                Vector3.Up);
        }

        // --- BEAT 3 (148..216): HYDRAULIC PISTON LAUNCHER ---
        if (lf == 148)
        {
            services.SetTool(ToolKind.Piston);
            // Place a Blue Pickup Truck right in front of our Hydraulic Piston (crystal clear view with zero smoke!)
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.Pickup, VoxelMaterial.StructuralSteel, pickupBase, rotY: 3, asDynamic: true, out _scPistonPickup);
            // Mount industrial yellow/steel voxel Hydraulic Piston pushing straight along -Z!
            tc.Piston.ScriptedMountPiston(pistonBase, Vector3.Forward, maxStrokeMeters: 2.85f);
            SetShowcaseBanner(
                "CONTRAPTION #3 · 100% VOXEL HYDRAULIC PISTON!",
                "Industrial Yellow Cylinder + Telescoping Chrome Voxel Ram Launching the Pickup!");
        }

        if (lf == 166)
        {
            tc.Piston.SetAllPistonsExtended(true, showToast: false);
        }

        // --- BEAT 4 (216..288): ELASTIC HELICAL VOXEL SPRING SLINGSHOT ---
        if (lf == 216)
        {
            services.SetTool(ToolKind.Spring);
            // Place a heavy dynamic Steel Cube pulled back cleanly in front of the Brick Mini-House
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.Cube, VoxelMaterial.StructuralSteel, springCubeStart, rotY: 0, asDynamic: true, out _scSpringCube);
            SetShowcaseBanner(
                "CONTRAPTION #4 · 100% VOXEL HELICAL BUNGEE SPRING!",
                "42-Segment Coiled Voxel Spring With Real Hooke's Law Slingshot Physics!");
        }

        if (lf == 226 && _scSpringCube != null && GodotObject.IsInstanceValid(_scSpringCube))
        {
            // Stretch 2 parallel elastic helical voxel springs from Brick Mini-House to Steel Cube!
            tc.Spring.ScriptedCreateSpring(springWallAnchor + new Vector3(-0.45f, 0f, 0f), _scSpringCube.GlobalPosition + new Vector3(-0.35f, 0.25f, 0f), null, _scSpringCube, restLengthRatio: 0.28f);
            tc.Spring.ScriptedCreateSpring(springWallAnchor + new Vector3( 0.45f, 0f, 0f), _scSpringCube.GlobalPosition + new Vector3( 0.35f, 0.25f, 0f), null, _scSpringCube, restLengthRatio: 0.28f);
        }

        // Smooth camera framing each contraption cleanly up-close!
        if (lf < 76)
        {
            float t = SmoothStep01(lf / 75.0f);
            Vector3 track = (_scRocketSedan != null && GodotObject.IsInstanceValid(_scRocketSedan))
                ? _scRocketSedan.GlobalPosition
                : rocketSedanBase;
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(rocketSedanBase.X, track.X, t), 1.35f, Mathf.Lerp(rocketSedanBase.Z + 0.5f, track.Z - 1.2f, t)),
                Mathf.Lerp(17.5f, 22.0f, t));
        }
        else if (lf < 148)
        {
            float t = SmoothStep01((lf - 76) / 72.0f);
            services.Camera?.FocusOn(
                new Vector3(motorMountPos.X, 1.45f, motorMountPos.Z - 0.5f),
                Mathf.Lerp(17.5f, 15.5f, t));
        }
        else if (lf < 216)
        {
            float t = SmoothStep01((lf - 148) / 68.0f);
            Vector3 track = (_scPistonPickup != null && GodotObject.IsInstanceValid(_scPistonPickup))
                ? _scPistonPickup.GlobalPosition
                : pickupBase;
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(pickupBase.X, track.X, t * 0.7f), 1.45f, Mathf.Lerp(pistonBase.Z - 1.2f, track.Z - 1.5f, t)),
                Mathf.Lerp(19.5f, 23.0f, t));
        }
        else
        {
            float t = SmoothStep01((lf - 216) / 72.0f);
            services.Camera?.FocusOn(
                new Vector3(springWallAnchor.X, 1.55f, Mathf.Lerp(springCubeStart.Z - 1.8f, springWallAnchor.Z + 1.4f, t)),
                Mathf.Lerp(21.0f, 18.5f, t));
        }
    }

    // =========================================================================
    // Chapter 2: Live Voxel Sculpting & Painting + Freeze Time Mid-Explosion!
    // =========================================================================
    private void StepIqChapter2SculptAndFreezeTime(
        SandboxServices services,
        ToolController tc,
        SingleWeaponShowcaseLayout layout,
        int lf)
    {
        IVoxelSandboxEngine? voxel = services.Structural as IVoxelSandboxEngine;
        if (voxel == null) return;

        Vector3 concreteWall = ToGdVec(layout.ConcreteWallCenter);
        Vector3 brickMini = ToGdVec(layout.MiniBrickCenter);
        Vector3 woodMini = ToGdVec(layout.MiniWoodCenter);
        Vector3 blastCenter = brickMini + new Vector3(0f, 1.25f, 0.45f);

        // --- BEAT 1 (0..112): LIVE VOXEL SCULPTING (ADD, CARVE, PAINT) ---
        if (lf == 0)
        {
            services.SetPaused(false);
            services.SetTool(ToolKind.Sculpt);
            services.SelectedMaterialId = "wood";
            tc.Sculpt.SetMode(SculptBrushMode.Add);
            tc.Sculpt.SetBrushSizeIndex(1);
            services.SetStressOverlay(false, showToast: false);
            tc.ClearAllToolState();
            tc.Interact.ExitVehicle(showToast: false);
            SetShowcaseBanner(
                "LIVE VOXEL SCULPTING · ADD, CARVE & PAINT IN-PLACE!",
                "Sculpt Organic Wood Arches, Carve Doorways Through Concrete, & Paint Into Glass!");
        }

        // 10..36: ADD a sculpted Wood voxel bridge/arch on top of the Concrete Wall!
        if (lf is >= 10 and <= 36 && lf % 4 == 2)
        {
            float s = (lf - 10) / 26.0f;
            Vector3 p = new(
                Mathf.Lerp(concreteWall.X - 1.2f, concreteWall.X + 1.2f, s),
                2.85f + MathF.Sin(s * MathF.PI) * 1.15f,
                concreteWall.Z);
            tc.Sculpt.ScriptedSculptAt(p, SculptBrushMode.Add, VoxelMaterial.WoodPlank, radiusMeters: 0.58f);
        }

        // 42..68: CARVE a crisp arched tunnel doorway clean through the solid Concrete Wall!
        if (lf == 42)
        {
            SetShowcaseBanner(
                "SCULPT CARVE (RMB) · CHISELING CLEAN CONCRETE TUNNEL!",
                "Right-Click Drag Carves Crisp Micro-Voxel Tunnels With Lossless Time Rewind!");
        }
        if (lf is >= 44 and <= 64 && lf % 4 == 0)
        {
            float s = (lf - 44) / 20.0f;
            Vector3 p = new(concreteWall.X, 0.75f + s * 1.15f, concreteWall.Z);
            tc.Sculpt.ScriptedSculptAt(p, SculptBrushMode.Carve, VoxelMaterial.Concrete, radiusMeters: 0.78f);
        }

        // 74..108: PAINT the entire Brick Mini-House front facade & roof into sparkling translucent GLASS!
        if (lf == 74)
        {
            services.SelectedMaterialId = "glass";
            tc.Sculpt.SetMode(SculptBrushMode.Paint);
            tc.Sculpt.SetBrushSizeIndex(2);
            SetShowcaseBanner(
                "SCULPT PAINT (R) · PAINTING BRICK HOUSE INTO GLASS!",
                "Repaint Any Existing Structure Into Glass, Wood, Steel, or Brick — Zero Voxels Lost!");
        }
        if (lf is >= 78 and <= 106 && lf % 4 == 2)
        {
            float s = (lf - 78) / 28.0f;
            Vector3 pFront = brickMini + new Vector3(Mathf.Lerp(-1.4f, 1.4f, s), 1.05f + MathF.Sin(s * MathF.PI) * 0.95f, 1.10f);
            Vector3 pRoof  = brickMini + new Vector3(Mathf.Lerp(-1.2f, 1.2f, s), 2.15f, 0.15f);
            tc.Sculpt.ScriptedSculptAt(pFront, SculptBrushMode.Paint, VoxelMaterial.Glass, radiusMeters: 1.05f);
            tc.Sculpt.ScriptedSculptAt(pRoof, SculptBrushMode.Paint, VoxelMaterial.Glass, radiusMeters: 0.95f);
        }

        // --- BEAT 2 (116..288): FREEZE TIME MID-EXPLOSION ORBIT + MID-FREEZE ROCKET CAR! ---
        if (lf == 118)
        {
            SetShowcaseBanner(
                "TRIGGERING BLAST -> FREEZING TIME MID-EXPLOSION!",
                "Press [Space] or [P] at Any Moment to Freeze Explosions & Flying Chunks in Mid-Air!");
        }

        if (lf == 128)
        {
            // Clean crisp structural shatter blast (no thick dark smoke blanket — flying red bricks, glass & bright sparks!)
            var blast = new BlastEvent(
                new System.Numerics.Vector3(blastCenter.X, blastCenter.Y, blastCenter.Z),
                Radius: 4.6f,
                Impulse: 380f,
                StructuralDamage: 620f,
                FireSplashRadius: 0f);
            services.Structural?.ApplyBlast(blast);
            services.Props?.ApplyBlastToProps(blast);
            services.ElementalFire?.SpawnFractureDustParticles(blastCenter, Vector3.Up, new Color(1.0f, 0.56f, 0.16f), count: 38, spreadRadius: 1.6f, speedScale: 2.2f);
            services.ElementalFire?.SpawnFractureDustParticles(blastCenter + Vector3.Up * 0.5f, Vector3.Up, new Color(0.62f, 0.92f, 1.0f), count: 28, spreadRadius: 1.8f, speedScale: 1.9f);
            services.Audio?.PlayBlast(blastCenter, 4.6f);
        }

        // 138: FREEZE TIME RIGHT AT PEAK MID-AIR FLYING CHUNKS & SPARKS!
        if (lf == 138)
        {
            services.SetPaused(true);
            SetShowcaseBanner(
                "❄ TIME FROZEN! ORBITING MID-AIR EXPLOSION & DEBRIS!",
                "100% Frozen Physics — Camera Orbit, Place Mode, Welding, Thrusters & Sculpting Stay Live!");
        }

        // 174: While TIME IS 100% FROZEN, place a Red Sedan + bolt 2 Rocket Thrusters onto it right facing the frozen debris!
        if (lf == 174)
        {
            Vector3 freezeCarPos = new(brickMini.X, 0f, brickMini.Z + 5.8f);
            services.SetTool(ToolKind.Thruster);
            voxel.StampPlaceableVoxelItem(PlaceableItemKind.Sedan, VoxelMaterial.StructuralSteel, freezeCarPos, rotY: 3, asDynamic: true, out _scFreezeSedan);
            if (_scFreezeSedan != null && GodotObject.IsInstanceValid(_scFreezeSedan))
            {
                tc.Thruster.ScriptedAttachThruster(_scFreezeSedan.GlobalPosition + new Vector3(-0.55f, 0.25f, 1.85f), Vector3.Back, _scFreezeSedan, 42_000f);
                tc.Thruster.ScriptedAttachThruster(_scFreezeSedan.GlobalPosition + new Vector3( 0.55f, 0.25f, 1.85f), Vector3.Back, _scFreezeSedan, 42_000f);
                tc.Thruster.SetAllThrustersFiring(true, showToast: false);
            }
            SetShowcaseBanner(
                "BUILT A ROCKET CAR WHILE TIME WAS COMPLETELY FROZEN!",
                "Now Pressing [Space] to UNFREEZE — Watch Frozen Debris & Rocket Car Resume!");
        }

        // 222: UNFREEZE TIME! Frozen chunks resume crashing down while the new Rocket Sedan blasts straight through!
        if (lf == 222)
        {
            services.SetPaused(false);
            SetShowcaseBanner(
                "▶ TIME RESUMED! FROZEN DEBRIS & ROCKET CAR UNLEASHED!",
                "All 4 Contraptions, Live Voxel Sculpting, Freeze Time & Procedural Audio Ready!");
        }

        // Camera Choreography: crisp closeup for Sculpt -> dramatic smooth camera sweep around crystal-clear frozen chunks -> aftermath
        if (lf < 74)
        {
            float t = SmoothStep01(lf / 74.0f);
            services.Camera?.FocusOn(
                new Vector3(concreteWall.X, 1.85f, concreteWall.Z + 0.4f),
                Mathf.Lerp(16.0f, 15.0f, t));
        }
        else if (lf < 138)
        {
            float t = SmoothStep01((lf - 74) / 64.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(concreteWall.X, brickMini.X, t), 1.85f, Mathf.Lerp(concreteWall.Z + 0.5f, brickMini.Z + 1.2f, t)),
                Mathf.Lerp(15.5f, 19.5f, t));
        }
        else if (lf < 222)
        {
            // Smooth cinematic pan & zoom across the 100%-FROZEN mid-air brick/glass chunks & newly built frozen Rocket Sedan!
            float t = SmoothStep01((lf - 138) / 84.0f);
            services.Camera?.FocusOn(
                new Vector3(brickMini.X + MathF.Sin(t * MathF.PI) * 2.0f, Mathf.Lerp(1.85f, 1.55f, t), Mathf.Lerp(brickMini.Z + 1.2f, brickMini.Z + 3.6f, t)),
                Mathf.Lerp(18.5f, 22.0f, t));
        }
        else
        {
            float t = SmoothStep01((lf - 222) / 66.0f);
            services.Camera?.FocusOn(
                new Vector3(Mathf.Lerp(brickMini.X + 0.4f, woodMini.X + 3.2f, t), 1.75f, Mathf.Lerp(brickMini.Z + 3.4f, brickMini.Z + 1.0f, t)),
                Mathf.Lerp(22.0f, 25.0f, t));
        }
    }
}
