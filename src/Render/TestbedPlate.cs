using System;
using DestructionSandbox.Core;
using Godot;

namespace DestructionSandbox.Render;

/// <summary>
/// Thick chamfered Floating Architectural Baseplate (StaticBody3D on Layer 1, 2.0m slab
/// with top deck at exact Y = 0.0) supporting instant 32m / 64m / 96m presets and a
/// sleek physical animated brushed-steel corner Wind Vane.
/// </summary>
public partial class TestbedPlate : Node3D, ITestbedPlate
{
    private const float SlabThickness = 2.0f;
    private const float TopChamfer = 0.14f;
    private const float BottomInsetHeight = 0.22f;
    private const float BottomInsetDepth = 0.34f;
    private const float VaneMaxCornerInset = 7.2f;

    public int SizeMeters { get; private set; } = 64;

    private StaticBody3D _body = null!;
    private CollisionShape3D _collisionShape = null!;
    private BoxShape3D _boxShape = null!;
    private MeshInstance3D _slabMeshInstance = null!;

    // Physical corner Wind Vane assembly
    private Node3D _windVaneRoot = null!;
    private Node3D _vanePivot = null!;
    private readonly Node3D[] _streamerSegments = new Node3D[3];

    private Vector3 _targetWind = new(2.5f, 0f, 1.0f);
    private float _currentYawRad;
    private float _yawVelocity;
    private float _smoothedSpeed = 2.7f;
    private float _flutterPhase;

    public override void _Ready()
    {
        Name = "TestbedPlate";

        int initialSize = SandboxServices.Instance?.Catalog?.Atmosphere?.BaseplateSizeMeters ?? 64;
        SizeMeters = SanitizeSize(initialSize);

        BuildBaseplateHierarchy();
        BuildWindVaneHierarchy();
        ApplyPlateGeometry(SizeMeters);

        if (SandboxServices.Instance != null)
        {
            SandboxServices.Instance.TestbedPlate = this;
        }
    }

    public override void _ExitTree()
    {
        if (SandboxServices.Instance != null && ReferenceEquals(SandboxServices.Instance.TestbedPlate, this))
        {
            SandboxServices.Instance.TestbedPlate = null;
        }
    }

    public void SetPlateSize(int sizeMeters)
    {
        int clamped = SanitizeSize(sizeMeters);
        if (clamped == SizeMeters && _slabMeshInstance?.Mesh != null)
            return;

        SizeMeters = clamped;
        ApplyPlateGeometry(SizeMeters);
    }

    public void SetWindIndicator(Vector3 windVec)
    {
        _targetWind = new Vector3(windVec.X, 0f, windVec.Z);
    }

    public override void _Process(double delta)
    {
        if (_vanePivot == null) return;

        float dt = Mathf.Clamp((float)delta, 0.0001f, 0.1f);
        float targetSpeed = _targetWind.Length();
        _smoothedSpeed = Mathf.Lerp(_smoothedSpeed, targetSpeed, 1f - Mathf.Exp(-5.0f * dt));

        // Compute target heading so the arrow & streamer point downwind (matching smoke & wind dial)
        float targetYaw = targetSpeed > 0.05f
            ? Mathf.Atan2(_targetWind.X, _targetWind.Z)
            : _currentYawRad;

        // Critically-damped spring yaw tracking + wind-gust aerodynamic chatter
        float angleDiff = Mathf.Wrap(targetYaw - _currentYawRad, -Mathf.Pi, Mathf.Pi);
        float stiffness = 18.0f + Mathf.Clamp(_smoothedSpeed * 2.2f, 0f, 38.0f);
        float damping = 2.0f * Mathf.Sqrt(stiffness) * 0.85f;
        _yawVelocity += (angleDiff * stiffness - _yawVelocity * damping) * dt;
        _currentYawRad = Mathf.Wrap(_currentYawRad + _yawVelocity * dt, -Mathf.Pi, Mathf.Pi);

        // High-frequency vibration scaling naturally with wind speed (calm -> breeze -> gale)
        float speedNorm = Mathf.Clamp(_smoothedSpeed / 16.0f, 0f, 1.5f);
        _flutterPhase += dt * (4.0f + speedNorm * 22.0f);

        float microJitterYaw = (Mathf.Sin(_flutterPhase * 1.37f) * 0.65f + Mathf.Sin(_flutterPhase * 2.91f) * 0.35f)
            * (0.012f + speedNorm * 0.065f);
        float microJitterPitch = Mathf.Sin(_flutterPhase * 1.93f) * speedNorm * 0.025f;

        _vanePivot.Rotation = new Vector3(microJitterPitch, _currentYawRad + microJitterYaw, 0f);

        // Articulated wind-streamer pennant trailing downwind: droops when calm, whips horizontally in gale
        float droopAngle = Mathf.Lerp(-0.78f, -0.04f, Mathf.Clamp(speedNorm * 1.15f, 0f, 1f));
        for (int i = 0; i < _streamerSegments.Length; i++)
        {
            var seg = _streamerSegments[i];
            if (seg == null) continue;

            float wavePhase = _flutterPhase - i * 1.05f;
            float amp = (0.03f + speedNorm * 0.22f) * (1.0f + i * 0.38f);
            float yawWave = Mathf.Sin(wavePhase) * amp;
            float pitchWave = droopAngle * (i == 0 ? 1.0f : 0.22f) + Mathf.Cos(wavePhase * 1.3f) * amp * 0.35f;
            seg.Rotation = new Vector3(pitchWave, yawWave, 0f);
        }
    }

    private static int SanitizeSize(int sizeMeters)
    {
        if (sizeMeters <= 0) return 64;
        return Mathf.Clamp(sizeMeters, 16, 128);
    }

    private void BuildBaseplateHierarchy()
    {
        _body = new StaticBody3D
        {
            Name = "BaseplateBody",
            CollisionLayer = 1, // Layer 1 = "Baseplate" in project.godot
            CollisionMask = 0,
            PhysicsMaterialOverride = new PhysicsMaterial
            {
                Friction = 0.86f,
                Bounce = 0.04f
            }
        };
        AddChild(_body);

        _boxShape = new BoxShape3D();
        _collisionShape = new CollisionShape3D
        {
            Name = "BaseplateCollider",
            Shape = _boxShape,
            Position = new Vector3(0f, -SlabThickness * 0.5f, 0f) // Top plane at exact Y = 0.0
        };
        _body.AddChild(_collisionShape);

        _slabMeshInstance = new MeshInstance3D
        {
            Name = "BaseplateMesh",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On
        };
        _body.AddChild(_slabMeshInstance);
    }

    private void ApplyPlateGeometry(int sizeMeters)
    {
        float half = sizeMeters * 0.5f;

        _boxShape.Size = new Vector3(sizeMeters, SlabThickness, sizeMeters);
        _collisionShape.Position = new Vector3(0f, -SlabThickness * 0.5f, 0f);

        _slabMeshInstance.Mesh = BuildChamferedPlinthMesh(half);
        _slabMeshInstance.MaterialOverride = PbrMaterialFactory.GetBaseplateMaterial(half);

        // Anchor physical Wind Vane cleanly onto the visible SW slab corner inside the default
        // isometric viewport (clear of all 4 showcase buildings and the right-side F1 drawer)
        if (_windVaneRoot != null)
        {
            float inset = Mathf.Clamp(half * 0.225f, 2.2f, VaneMaxCornerInset);
            _windVaneRoot.Position = new Vector3(-half + inset, 0f, half - inset);
        }
    }

    /// <summary>
    /// Builds a thick chamfered architectural plinth mesh with:
    /// - Flat studio top deck at exact Y = 0.0
    /// - Crisp 45-degree 0.14m perimeter bevel
    /// - Vertical monolith slab skirt down to Y = -1.78m
    /// - Stepped shadow-reveal inset plinth base down to Y = -2.0m
    /// </summary>
    private static ArrayMesh BuildChamferedPlinthMesh(float half)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        float topInset = Mathf.Max(1.0f, half - TopChamfer);
        float bottomInset = Mathf.Max(0.5f, half - BottomInsetDepth);
        float yTop = 0.0f;
        float yBevel = -TopChamfer;
        float ySkirtBot = -(SlabThickness - BottomInsetHeight);
        float yBot = -SlabThickness;

        // Corner rings in CW order when viewed from +Y (top)
        Vector3[] rTop = Ring(topInset, yTop);
        Vector3[] rBevel = Ring(half, yBevel);
        Vector3[] rSkirtBot = Ring(half, ySkirtBot);
        Vector3[] rInsetTop = Ring(bottomInset, ySkirtBot);
        Vector3[] rBot = Ring(bottomInset, yBot);

        // 1. Top flat studio deck (normal +Y)
        AddQuad(st, rTop[0], rTop[1], rTop[2], rTop[3], Vector3.Up);

        // 2. Perimeter 45-degree chamfer bevels, vertical slab skirts, shadow-gap ledge, and base plinth
        for (int i = 0; i < 4; i++)
        {
            int next = (i + 1) & 3;

            // Top chamfer bevel (outward 45-degree normal)
            AddQuadAutoNormal(st, rTop[i], rBevel[i], rBevel[next], rTop[next]);

            // Vertical outer monolith wall
            AddQuadAutoNormal(st, rBevel[i], rSkirtBot[i], rSkirtBot[next], rBevel[next]);

            // Horizontal shadow-reveal underside step (normal -Y)
            AddQuad(st, rSkirtBot[i], rInsetTop[i], rInsetTop[next], rSkirtBot[next], Vector3.Down);

            // Lower recessed plinth skirt
            AddQuadAutoNormal(st, rInsetTop[i], rBot[i], rBot[next], rInsetTop[next]);
        }

        // 3. Bottom soffit cap (normal -Y)
        AddQuad(st, rBot[3], rBot[2], rBot[1], rBot[0], Vector3.Down);

        return st.Commit();
    }

    private static Vector3[] Ring(float h, float y) =>
    [
        new(-h, y, -h), // 0: NW
        new( h, y, -h), // 1: NE
        new( h, y,  h), // 2: SE
        new(-h, y,  h), // 3: SW
    ];

    private static void AddQuad(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal)
    {
        st.SetNormal(normal);
        st.SetUV(new Vector2(a.X, a.Z));
        st.AddVertex(a);

        st.SetNormal(normal);
        st.SetUV(new Vector2(b.X, b.Z));
        st.AddVertex(b);

        st.SetNormal(normal);
        st.SetUV(new Vector2(c.X, c.Z));
        st.AddVertex(c);

        st.SetNormal(normal);
        st.SetUV(new Vector2(a.X, a.Z));
        st.AddVertex(a);

        st.SetNormal(normal);
        st.SetUV(new Vector2(c.X, c.Z));
        st.AddVertex(c);

        st.SetNormal(normal);
        st.SetUV(new Vector2(d.X, d.Z));
        st.AddVertex(d);
    }

    private static void AddQuadAutoNormal(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        // Godot front-face winding is CW; outward normal is (c - a) x (b - a)
        Vector3 n = (c - a).Cross(b - a).Normalized();
        AddQuad(st, a, b, c, d, n);
    }

    private void BuildWindVaneHierarchy()
    {
        _windVaneRoot = new Node3D
        {
            Name = "CornerWindVane",
            Scale = Vector3.One * 1.40f,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_windVaneRoot);

        // Materials: brushed architectural steel + anodized dark slate collar + crisp vermilion indicator
        var steelMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#687482"),
            Metallic = 0.88f,
            Roughness = 0.26f
        };
        var darkMetalMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#222831"),
            Metallic = 0.72f,
            Roughness = 0.36f
        };
        var accentMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#E64A28"),
            Metallic = 0.16f,
            Roughness = 0.32f
        };
        var streamerMat = new StandardMaterial3D
        {
            AlbedoColor = Color.FromHtml("#F25C34"),
            Metallic = 0.05f,
            Roughness = 0.48f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        // 1. Recessed circular architectural compass pad + stepped mounting flange at Y = 0.0
        var compassPad = new MeshInstance3D
        {
            Name = "CompassPlinthPad",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.56f,
                BottomRadius = 0.62f,
                Height = 0.06f,
                RadialSegments = 28
            },
            Position = new Vector3(0f, 0.03f, 0f),
            MaterialOverride = darkMetalMat
        };
        _windVaneRoot.AddChild(compassPad);

        var baseFlange = new MeshInstance3D
        {
            Name = "MountingFlange",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.26f,
                BottomRadius = 0.34f,
                Height = 0.14f,
                RadialSegments = 20
            },
            Position = new Vector3(0f, 0.10f, 0f),
            MaterialOverride = steelMat
        };
        _windVaneRoot.AddChild(baseFlange);

        // Crisp cardinal N/E/S/W compass ticks on plinth pad
        for (int i = 0; i < 4; i++)
        {
            float ang = i * Mathf.Pi * 0.5f;
            var pip = new MeshInstance3D
            {
                Name = $"CardinalPip_{i}",
                Mesh = new BoxMesh { Size = new Vector3(0.045f, 0.03f, 0.18f) },
                Position = new Vector3(Mathf.Sin(ang) * 0.43f, 0.07f, Mathf.Cos(ang) * 0.43f),
                Rotation = new Vector3(0f, ang, 0f),
                MaterialOverride = i == 0 ? accentMat : steelMat
            };
            _windVaneRoot.AddChild(pip);
        }

        // 2. Tapered brushed-steel spire mast (3.6m tall)
        var mast = new MeshInstance3D
        {
            Name = "SpireMast",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.024f,
                BottomRadius = 0.068f,
                Height = 3.55f,
                RadialSegments = 16
            },
            Position = new Vector3(0f, 1.825f, 0f),
            MaterialOverride = steelMat
        };
        _windVaneRoot.AddChild(mast);

        // Top finial sphere
        var finial = new MeshInstance3D
        {
            Name = "ApexFinial",
            Mesh = new SphereMesh { Radius = 0.055f, Height = 0.11f, RadialSegments = 14, Rings = 8 },
            Position = new Vector3(0f, 3.62f, 0f),
            MaterialOverride = darkMetalMat
        };
        _windVaneRoot.AddChild(finial);

        // 3. Rotating aerodynamic wind arrow & articulated trailing streamer at Y = 3.22m
        _vanePivot = new Node3D
        {
            Name = "VanePivot",
            Position = new Vector3(0f, 3.22f, 0f)
        };
        _windVaneRoot.AddChild(_vanePivot);

        // Hub collar
        var hub = new MeshInstance3D
        {
            Name = "PivotHub",
            Mesh = new CylinderMesh { TopRadius = 0.055f, BottomRadius = 0.055f, Height = 0.14f, RadialSegments = 16 },
            MaterialOverride = darkMetalMat
        };
        _vanePivot.AddChild(hub);

        // Horizontal cross-rod along local Z (pointing downwind toward +Z)
        var shaft = new MeshInstance3D
        {
            Name = "VaneShaft",
            Mesh = new CylinderMesh { TopRadius = 0.018f, BottomRadius = 0.018f, Height = 1.68f, RadialSegments = 12 },
            Rotation = new Vector3(Mathf.Pi * 0.5f, 0f, 0f),
            Position = new Vector3(0f, 0f, 0.06f),
            MaterialOverride = steelMat
        };
        _vanePivot.AddChild(shaft);

        // Sharp vermilion downwind nose cone at +Z
        var arrowHead = new MeshInstance3D
        {
            Name = "ArrowCone",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.004f,
                BottomRadius = 0.115f,
                Height = 0.42f,
                RadialSegments = 4
            },
            Rotation = new Vector3(Mathf.Pi * 0.5f, 0f, Mathf.Pi * 0.25f),
            Position = new Vector3(0f, 0f, 0.94f),
            MaterialOverride = accentMat
        };
        _vanePivot.AddChild(arrowHead);

        // Sleek brushed-steel vertical stabilizer tail fin at -Z
        var tailFin = new MeshInstance3D
        {
            Name = "TailFin",
            Mesh = BuildTailFinMesh(),
            Position = new Vector3(0f, 0f, -0.78f),
            MaterialOverride = steelMat
        };
        _vanePivot.AddChild(tailFin);

        // Counterweight ring at tail tip
        var counterWeight = new MeshInstance3D
        {
            Name = "CounterWeight",
            Mesh = new SphereMesh { Radius = 0.052f, Height = 0.104f, RadialSegments = 12, Rings = 8 },
            Position = new Vector3(0f, 0f, -0.82f),
            MaterialOverride = darkMetalMat
        };
        _vanePivot.AddChild(counterWeight);

        // 4. Articulated 3-segment architectural wind streamer trailing along +Z from behind the hub
        Node3D parent = _vanePivot;
        float[] segLengths = [0.46f, 0.44f, 0.40f];
        float[] segHeights = [0.14f, 0.11f, 0.075f];
        for (int i = 0; i < _streamerSegments.Length; i++)
        {
            var segPivot = new Node3D
            {
                Name = $"StreamerSeg_{i}",
                Position = i == 0
                    ? new Vector3(0f, -0.04f, 0.24f)
                    : new Vector3(0f, 0f, segLengths[i - 1])
            };
            parent.AddChild(segPivot);

            var ribbon = new MeshInstance3D
            {
                Name = $"RibbonMesh_{i}",
                Mesh = new BoxMesh { Size = new Vector3(0.012f, segHeights[i], segLengths[i]) },
                Position = new Vector3(0f, 0f, segLengths[i] * 0.5f),
                MaterialOverride = streamerMat
            };
            segPivot.AddChild(ribbon);

            _streamerSegments[i] = segPivot;
            parent = segPivot;
        }
    }

    private static ArrayMesh BuildTailFinMesh()
    {
        // Sleek swept architectural vertical vane fin (thin double-sided trapezoid)
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        float halfT = 0.012f;
        Vector3 p0 = new(0f, -0.14f, 0.24f);
        Vector3 p1 = new(0f,  0.22f, 0.12f);
        Vector3 p2 = new(0f,  0.28f, -0.26f);
        Vector3 p3 = new(0f, -0.16f, -0.20f);

        Vector3 offset = new(halfT, 0f, 0f);
        // Right side (+X) and Left side (-X)
        AddQuad(st, p0 + offset, p1 + offset, p2 + offset, p3 + offset, Vector3.Right);
        AddQuad(st, p3 - offset, p2 - offset, p1 - offset, p0 - offset, Vector3.Left);
        // Perimeter watertight caps (all outward CW normals)
        AddQuadAutoNormal(st, p0 + offset, p0 - offset, p1 - offset, p1 + offset); // Front
        AddQuadAutoNormal(st, p1 + offset, p1 - offset, p2 - offset, p2 + offset); // Top
        AddQuadAutoNormal(st, p2 + offset, p2 - offset, p3 - offset, p3 + offset); // Rear
        AddQuadAutoNormal(st, p3 + offset, p3 - offset, p0 - offset, p0 + offset); // Bottom

        return st.Commit();
    }
}
