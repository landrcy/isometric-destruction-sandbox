using System;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.VFX;

/// <summary>
/// Procedural 3D micro-voxel-stepped Seismic Ravine chasm (-5.25m deep below Y=0):
///  - Builds two opposing jagged voxel-terraced cliff walls (Left &amp; Right halves) matching
///    <see cref="EarthquakeMath.EvaluateZigzagOffset"/> on the exact 0.125m grid.
///  - Stratified concrete top lip -> weathered grey bedrock -> deep basalt strata -> dark abyss floor
///    with a solid Jolt bottom catcher so falling buildings &amp; bricks pile visibly inside the trench!
///  - Physically slides open (0 -> 3.5m wide) and slides back shut (3.5m -> 0) as the quake closes &amp; restores!
/// </summary>
public partial class EarthquakeRavineNode : Node3D
{
    private Node3D _leftWallRoot = null!;
    private Node3D _rightWallRoot = null!;
    private MeshInstance3D _abyssFloor = null!;
    private StaticBody3D _abyssColliderBody = null!;
    private CpuParticles3D _rimDust = null!;
    private CpuParticles3D _pebbleSpray = null!;

    private float _halfLen;
    private float _maxHalfWidth;
    private float _seed;

    public void Initialize(Vector3 center, Vector3 faultDir, float halfLen, float maxHalfWidth, float seed)
    {
        Name = "EarthquakeVoxelRavine";
        _halfLen = halfLen;
        _maxHalfWidth = maxHalfWidth;
        _seed = seed;

        Vector2 d2 = new(faultDir.X, faultDir.Z);
        if (d2.LengthSquared() < 1e-6f) d2 = Vector2.Right;
        d2 = d2.Normalized();
        Vector3 dir3 = new(d2.X, 0f, d2.Y);
        Vector3 perp3 = new(-d2.Y, 0f, d2.X);

        Position = new Vector3(center.X, 0f, center.Z);
        Basis = new Basis(dir3, Vector3.Up, perp3);

        BuildTerracedVoxelWalls();
        BuildAbyssFloorAndParticles();
        SetOpenFraction(0.01f, isClosing: false);
    }

    private void BuildTerracedVoxelWalls()
    {
        _leftWallRoot = new Node3D { Name = "RavineLeftVoxelWall" };
        _rightWallRoot = new Node3D { Name = "RavineRightVoxelWall" };
        AddChild(_leftWallRoot);
        AddChild(_rightWallRoot);

        var wallMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.88f,
            Metallic = 0.04f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        // Build crisp, stratified 0.25m-stepped micro-voxel rock terraces on BOTH cliff faces!
        var leftSt = new SurfaceTool();
        leftSt.Begin(Mesh.PrimitiveType.Triangles);
        var rightSt = new SurfaceTool();
        rightSt.Begin(Mesh.PrimitiveType.Triangles);

        const float stepAlong = 0.25f; // Exact 2-voxel longitudinal blocks matching EarthquakeMath.EvaluateZigzagOffset!
        const float depth = EarthquakeMath.RavineDepthMeters;

        // 5 stratified depth tiers (top concrete lip -> light stone -> mid rock -> dark slate -> deep basalt)
        (float yTop, float yBot, float inset, Color col)[] strata =
        [
            (-0.01f, -0.50f, 0.00f, new Color(0.62f, 0.63f, 0.64f)), // Cut concrete baseplate lip
            (-0.50f, -1.50f, 0.125f, new Color(0.46f, 0.43f, 0.39f)), // Weathered upper bedrock
            (-1.50f, -2.75f, 0.25f, new Color(0.34f, 0.31f, 0.28f)), // Dark fractured subsoil rock
            (-2.75f, -4.00f, 0.375f, new Color(0.22f, 0.20f, 0.19f)), // Deep granite strata
            (-4.00f, -depth, 0.50f, new Color(0.11f, 0.10f, 0.10f))   // Shadowy basalt abyss wall
        ];

        for (float a = -_halfLen; a < _halfLen; a += stepAlong)
        {
            float a0 = a;
            float a1 = MathF.Min(_halfLen, a + stepAlong);
            float midA = (a0 + a1) * 0.5f;

            float peakHalfW = EarthquakeMath.EvaluateHalfWidthAt(midA, _halfLen, _maxHalfWidth);
            if (peakHalfW <= 0.04f) continue;

            float zig = EarthquakeMath.EvaluateZigzagOffset(midA, _seed);
            // Subtle deterministic vertical strata jitter per column so it reads unmistakably like real carved voxels!
            int h = (int)MathF.Floor(midA * 4.0f) * 73856093 ^ (int)(_seed * 997f);
            float colJitter = ((h & 3) - 1) * 0.0625f;

            for (int s = 0; s < strata.Length; s++)
            {
                var (yTop, yBot, inset, baseCol) = strata[s];
                float shade = 0.88f + (((h >> (s * 2)) & 7) / 7.0f) * 0.22f;
                Color faceCol = new(baseCol.R * shade, baseCol.G * shade, baseCol.B * shade);
                Color ledgeCol = new(faceCol.R * 1.18f, faceCol.G * 1.18f, faceCol.B * 1.18f);

                // Left wall sits on +Z side (slides +Z from zig), Right wall sits on -Z side (slides -Z from zig)
                // We build each wall at local Z = zig ± (peakHalfW - _maxHalfWidth) so when root translates by ±openFrac*_maxHalfWidth,
                // at openFrac = 1.0 the wall lip sits EXACTLY at zig ± peakHalfW!
                float taperDelta = peakHalfW - _maxHalfWidth;
                float zLeftFace = zig + taperDelta - inset + colJitter;
                float zRightFace = zig - taperDelta + inset - colJitter;

                // Vertical cliff face + horizontal voxel terrace ledge on +Z wall
                AddQuad(leftSt,
                    new Vector3(a0, yTop, zLeftFace),
                    new Vector3(a1, yTop, zLeftFace),
                    new Vector3(a1, yBot, zLeftFace),
                    new Vector3(a0, yBot, zLeftFace),
                    Vector3.Forward, faceCol);

                // Top horizontal ledge step
                AddQuad(leftSt,
                    new Vector3(a0, yTop, zLeftFace),
                    new Vector3(a1, yTop, zLeftFace),
                    new Vector3(a1, yTop, zLeftFace + 0.55f),
                    new Vector3(a0, yTop, zLeftFace + 0.55f),
                    Vector3.Up, ledgeCol);

                // Vertical cliff face + horizontal voxel terrace ledge on -Z wall
                AddQuad(rightSt,
                    new Vector3(a1, yTop, zRightFace),
                    new Vector3(a0, yTop, zRightFace),
                    new Vector3(a0, yBot, zRightFace),
                    new Vector3(a1, yBot, zRightFace),
                    Vector3.Back, faceCol);

                AddQuad(rightSt,
                    new Vector3(a0, yTop, zRightFace - 0.55f),
                    new Vector3(a1, yTop, zRightFace - 0.55f),
                    new Vector3(a1, yTop, zRightFace),
                    new Vector3(a0, yTop, zRightFace),
                    Vector3.Up, ledgeCol);
            }
        }

        leftSt.GenerateNormals();
        rightSt.GenerateNormals();

        _leftWallRoot.AddChild(new MeshInstance3D
        {
            Name = "LeftVoxelTerraces",
            Mesh = leftSt.Commit(),
            MaterialOverride = wallMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });
        _rightWallRoot.AddChild(new MeshInstance3D
        {
            Name = "RightVoxelTerraces",
            Mesh = rightSt.Commit(),
            MaterialOverride = wallMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });
    }

    private void BuildAbyssFloorAndParticles()
    {
        float depth = EarthquakeMath.RavineDepthMeters;

        // Deep dark shadow abyss floor at Y = -5.25m (prevents seeing empty sky through the chasm!)
        var abyssMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.05f, 0.045f, 0.045f)
        };
        _abyssFloor = new MeshInstance3D
        {
            Name = "RavineAbyssFloor",
            Mesh = new PlaneMesh { Size = new Vector2(_halfLen * 2.2f, _maxHalfWidth * 3.8f) },
            MaterialOverride = abyssMat,
            Position = new Vector3(0f, -depth + 0.02f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_abyssFloor);

        // Solid Jolt floor catcher at Y = -5.25m so falling bricks & wall chunks visibly pile inside the ravine!
        _abyssColliderBody = new StaticBody3D
        {
            Name = "RavineAbyssCollider",
            CollisionLayer = 1,
            CollisionMask = 0,
            Position = new Vector3(0f, -depth - 0.5f, 0f)
        };
        _abyssColliderBody.AddChild(new CollisionShape3D
        {
            Shape = new BoxShape3D { Size = new Vector3(_halfLen * 2.4f, 1.0f, _maxHalfWidth * 4.2f) }
        });
        AddChild(_abyssColliderBody);

        // Billowing seismic concrete & rock dust rising along the tearing fault line
        var dustMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var dustGrad = new Gradient();
        dustGrad.SetOffset(0, 0.0f);
        dustGrad.SetColor(0, new Color(0.72f, 0.68f, 0.62f, 0.56f));
        dustGrad.SetOffset(1, 0.65f);
        dustGrad.SetColor(1, new Color(0.54f, 0.50f, 0.46f, 0.28f));
        dustGrad.AddPoint(1.0f, new Color(0.45f, 0.42f, 0.40f, 0.0f));

        _rimDust = new CpuParticles3D
        {
            Name = "RavineSeismicDust",
            Amount = 160,
            Lifetime = 2.6f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new SphereMesh { Radius = 0.24f, Height = 0.48f, RadialSegments = 8, Rings = 5, Material = dustMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(_halfLen * 0.92f, 0.25f, 1.25f),
            Direction = Vector3.Up,
            Spread = 42f,
            Gravity = new Vector3(0f, 0.45f, 0f),
            InitialVelocityMin = 1.2f,
            InitialVelocityMax = 3.8f,
            ScaleAmountMin = 0.7f,
            ScaleAmountMax = 2.1f,
            ColorRamp = dustGrad,
            Position = new Vector3(0f, 0.12f, 0f)
        };
        AddChild(_rimDust);

        // Jumping voxel rock pebbles & concrete chips bouncing up from the seismic fissure!
        var pebbleMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true
        };
        _pebbleSpray = new CpuParticles3D
        {
            Name = "RavineRockPebbles",
            Amount = 110,
            Lifetime = 1.45f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.14f, 0.14f, 0.14f), Material = pebbleMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(_halfLen * 0.88f, 0.15f, 1.15f),
            Direction = Vector3.Up,
            Spread = 52f,
            Gravity = new Vector3(0f, -12.5f, 0f),
            InitialVelocityMin = 3.5f,
            InitialVelocityMax = 8.5f,
            ScaleAmountMin = 0.55f,
            ScaleAmountMax = 1.45f,
            Color = new Color(0.56f, 0.53f, 0.49f),
            Position = new Vector3(0f, 0.08f, 0f)
        };
        AddChild(_pebbleSpray);
    }

    public void SetOpenFraction(float openFrac, bool isClosing)
    {
        float f = Math.Clamp(openFrac, 0f, 1f);
        float offset = f * _maxHalfWidth;
        _leftWallRoot.Position = new Vector3(0f, 0f, offset);
        _rightWallRoot.Position = new Vector3(0f, 0f, -offset);

        bool visibleChasm = f > 0.02f;
        _leftWallRoot.Visible = visibleChasm;
        _rightWallRoot.Visible = visibleChasm;
        _abyssFloor.Visible = visibleChasm;

        // Burst dust & pebbles actively during opening AND closing tectonic grinding!
        bool grinding = (f > 0.04f && f < 0.98f) || isClosing;
        _rimDust.Emitting = grinding;
        _pebbleSpray.Emitting = grinding;
    }

    private static void AddQuad(
        SurfaceTool st,
        Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3,
        Vector3 normal,
        Color color)
    {
        st.SetNormal(normal);
        st.SetColor(color);
        st.AddVertex(v0);
        st.SetColor(color);
        st.AddVertex(v1);
        st.SetColor(color);
        st.AddVertex(v2);

        st.SetNormal(normal);
        st.SetColor(color);
        st.AddVertex(v0);
        st.SetColor(color);
        st.AddVertex(v2);
        st.SetColor(color);
        st.AddVertex(v3);
    }
}
