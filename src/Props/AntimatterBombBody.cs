using System;
using DestructionSandbox.Core;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// WorldBox-style sky-dropped Antimatter Bomb warhead:
/// - Sleek obsidian-black &amp; dark-gunmetal containment canister with glowing electric-violet fin tips,
///   an open central magnetic chamber housing a pulsing pitch-black singularity orb, and spinning
///   ultraviolet containment rings.
/// - Plunges briskly straight down onto the aimed target with a trailing black-violet particle wake.
/// - On first swept impact with any solid voxel/prop or the concrete arena floor, instantly triggers
///   total Antimatter annihilation (<see cref="SandboxServices.TriggerAntimatterAnnihilation"/>) and
///   spawns <see cref="AntimatterVortexVfx"/>.
/// </summary>
public partial class AntimatterBombBody : Node3D
{
    public float RadiusMeters { get; private set; } = AntimatterMath.DefaultRadiusMeters;
    public bool IsDetonated { get; private set; }

    private Vector3 _spawnPos;
    private float _targetY;
    private float _elapsed;

    private Node3D _ringA = null!;
    private Node3D _ringB = null!;
    private MeshInstance3D _coreOrb = null!;
    private OmniLight3D _glowLight = null!;
    private CpuParticles3D _trailParticles = null!;

    public void Initialize(Vector3 spawnWorldPos, float targetY, float radiusMeters)
    {
        Name = "AntimatterBombDrop";
        _spawnPos = spawnWorldPos;
        _targetY = MathF.Max(0.15f, targetY);
        RadiusMeters = MathF.Max(0.8f, radiusMeters);
        _elapsed = 0f;
        IsDetonated = false;

        if (IsInsideTree())
            GlobalPosition = spawnWorldPos;
        else
            Position = spawnWorldPos;

        BuildWarheadVisuals();
    }

    private void BuildWarheadVisuals()
    {
        var obsidianMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.06f, 0.05f, 0.09f),
            Roughness = 0.34f,
            Metallic = 0.68f
        };
        var gunmetalMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.14f, 0.13f, 0.19f),
            Roughness = 0.38f,
            Metallic = 0.82f
        };
        var violetGlowMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.62f, 0.28f, 0.96f),
            EmissionEnabled = true,
            Emission = new Color(0.46f, 0.12f, 0.88f),
            EmissionEnergyMultiplier = 2.8f
        };
        var pitchVoidMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.01f, 0.002f, 0.025f)
        };

        // Nose cone pointing downward (-Y)
        var nose = new MeshInstance3D
        {
            Name = "NoseCone",
            Position = new Vector3(0f, -0.44f, 0f),
            RotationDegrees = new Vector3(180f, 0f, 0f),
            Mesh = new CylinderMesh
            {
                TopRadius = 0.04f,
                BottomRadius = 0.26f,
                Height = 0.40f,
                RadialSegments = 14,
                Material = obsidianMat
            }
        };
        AddChild(nose);

        // Lower & upper magnetic containment collars framing the exposed singularity core
        var lowerCollar = new MeshInstance3D
        {
            Name = "LowerCollar",
            Position = new Vector3(0f, -0.20f, 0f),
            Mesh = new CylinderMesh
            {
                TopRadius = 0.27f,
                BottomRadius = 0.26f,
                Height = 0.12f,
                RadialSegments = 14,
                Material = gunmetalMat
            }
        };
        AddChild(lowerCollar);

        var upperCollar = new MeshInstance3D
        {
            Name = "UpperCollar",
            Position = new Vector3(0f, 0.24f, 0f),
            Mesh = new CylinderMesh
            {
                TopRadius = 0.25f,
                BottomRadius = 0.27f,
                Height = 0.18f,
                RadialSegments = 14,
                Material = gunmetalMat
            }
        };
        AddChild(upperCollar);

        // Tail cap + 4 swept obsidian tail fins with electric-violet trim
        var tailCap = new MeshInstance3D
        {
            Name = "TailCap",
            Position = new Vector3(0f, 0.46f, 0f),
            Mesh = new CylinderMesh
            {
                TopRadius = 0.16f,
                BottomRadius = 0.24f,
                Height = 0.28f,
                RadialSegments = 14,
                Material = obsidianMat
            }
        };
        AddChild(tailCap);

        for (int i = 0; i < 4; i++)
        {
            float yaw = i * 90f;
            var finPivot = new Node3D
            {
                Name = $"Fin_{i}",
                Position = new Vector3(0f, 0.44f, 0f),
                RotationDegrees = new Vector3(0f, yaw, 0f)
            };
            AddChild(finPivot);

            var fin = new MeshInstance3D
            {
                Position = new Vector3(0.24f, 0.04f, 0f),
                Mesh = new BoxMesh
                {
                    Size = new Vector3(0.22f, 0.30f, 0.045f),
                    Material = obsidianMat
                }
            };
            finPivot.AddChild(fin);

            var finTip = new MeshInstance3D
            {
                Position = new Vector3(0.35f, 0.06f, 0f),
                Mesh = new BoxMesh
                {
                    Size = new Vector3(0.032f, 0.24f, 0.052f),
                    Material = violetGlowMat
                }
            };
            finPivot.AddChild(finTip);

            // 4 slim containment struts connecting lower & upper collars
            var strut = new MeshInstance3D
            {
                Position = new Vector3(0.23f, -0.42f, 0f),
                Mesh = new BoxMesh
                {
                    Size = new Vector3(0.035f, 0.38f, 0.035f),
                    Material = gunmetalMat
                }
            };
            finPivot.AddChild(strut);
        }

        // Exposed suspended pitch-black singularity orb inside the magnetic waist
        _coreOrb = new MeshInstance3D
        {
            Name = "ContainedSingularity",
            Position = new Vector3(0f, 0.02f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new SphereMesh
            {
                Radius = 0.145f,
                Height = 0.29f,
                RadialSegments = 14,
                Rings = 10,
                Material = pitchVoidMat
            }
        };
        AddChild(_coreOrb);

        // Two glowing spinning ultraviolet containment gyro rings
        _ringA = new Node3D { Name = "GyroRingA", Position = new Vector3(0f, 0.02f, 0f) };
        _ringA.AddChild(new MeshInstance3D
        {
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new TorusMesh
            {
                InnerRadius = 0.20f,
                OuterRadius = 0.235f,
                Rings = 20,
                RingSegments = 6,
                Material = violetGlowMat
            }
        });
        AddChild(_ringA);

        _ringB = new Node3D
        {
            Name = "GyroRingB",
            Position = new Vector3(0f, 0.02f, 0f),
            RotationDegrees = new Vector3(68f, 0f, 35f)
        };
        _ringB.AddChild(new MeshInstance3D
        {
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new TorusMesh
            {
                InnerRadius = 0.19f,
                OuterRadius = 0.22f,
                Rings = 20,
                RingSegments = 6,
                Material = violetGlowMat
            }
        });
        AddChild(_ringB);

        _glowLight = new OmniLight3D
        {
            Name = "DropVioletGlow",
            Position = new Vector3(0f, 0.02f, 0f),
            LightColor = new Color(0.72f, 0.25f, 1.0f),
            LightEnergy = 4.2f,
            OmniRange = 5.5f,
            ShadowEnabled = false
        };
        AddChild(_glowLight);

        // Crisp pitch-black trailing motes with a subtle dark-violet hint behind the falling warhead
        var trailGrad = new Gradient();
        trailGrad.AddPoint(0.0f, new Color(0.02f, 0.005f, 0.04f, 1.0f));
        trailGrad.AddPoint(0.45f, new Color(0.24f, 0.05f, 0.50f, 0.80f));
        trailGrad.AddPoint(1.0f, new Color(0.01f, 0.00f, 0.03f, 0.0f));

        var trailMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            VertexColorUseAsAlbedo = true
        };

        _trailParticles = new CpuParticles3D
        {
            Name = "AntimatterTrail",
            Position = new Vector3(0f, 0.45f, 0f),
            LocalCoords = false,
            Emitting = true,
            Amount = 24,
            Lifetime = 0.34f,
            Randomness = 0.35f,
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = 0.14f,
            Direction = Vector3.Up,
            Spread = 22f,
            Gravity = new Vector3(0f, 2.0f, 0f),
            InitialVelocityMin = 0.6f,
            InitialVelocityMax = 1.8f,
            ScaleAmountMin = 0.70f,
            ScaleAmountMax = 1.35f,
            ColorRamp = trailGrad,
            Mesh = new SphereMesh
            {
                Radius = 0.075f,
                Height = 0.15f,
                RadialSegments = 6,
                Rings = 4,
                Material = trailMat
            }
        };
        AddChild(_trailParticles);
    }

    public override void _PhysicsProcess(double delta)
    {
        if (IsDetonated) return;

        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            QueueFree();
            return;
        }

        float dt = (float)delta;
        Vector3 prevPos = GlobalPosition;
        _elapsed += dt;

        var nextSys = AntimatterMath.EvaluateDropPosition(
            new System.Numerics.Vector3(_spawnPos.X, _spawnPos.Y, _spawnPos.Z),
            _elapsed);
        Vector3 nextPos = new(nextSys.X, nextSys.Y, nextSys.Z);

        // Animate containment gyro rings and pulsing black core while falling
        _ringA.Rotation = new Vector3(_elapsed * 7.5f, _elapsed * 11.0f, 0f);
        _ringB.Rotation = new Vector3(-_elapsed * 9.0f, _elapsed * 6.5f, _elapsed * 5.0f);
        float pulse = 0.92f + 0.14f * MathF.Sin(_elapsed * 26.0f);
        _coreOrb.Scale = Vector3.One * pulse;

        // Swept raycast down along the fall segment so fast falling bombs NEVER tunnel past thin roofs/floors!
        World3D? world3D = GetWorld3D();
        if (world3D != null)
        {
            var query = PhysicsRayQueryParameters3D.Create(prevPos, nextPos + Vector3.Down * 0.45f, PhysicsLayers.SolidWorld);
            var hit = world3D.DirectSpaceState.IntersectRay(query);
            if (hit.Count > 0)
            {
                Vector3 impactPos = (Vector3)hit["position"];
                DetonateAt(impactPos);
                return;
            }
        }

        if (nextPos.Y <= MathF.Max(0.20f, _targetY))
        {
            DetonateAt(new Vector3(nextPos.X, MathF.Max(0.18f, _targetY), nextPos.Z));
            return;
        }

        GlobalPosition = nextPos;
    }

    private void DetonateAt(Vector3 impactPos)
    {
        if (IsDetonated) return;
        IsDetonated = true;

        Node? vfxHost = GetParent();
        if (vfxHost != null && GodotObject.IsInstanceValid(vfxHost))
        {
            var vortex = new AntimatterVortexVfx();
            vfxHost.AddChild(vortex);
            vortex.Initialize(impactPos, RadiusMeters, liveProgressiveMode: true);
        }

        SandboxServices.Instance?.PlayAntimatterImpactFeedback(impactPos, RadiusMeters);
        QueueFree();
    }
}
