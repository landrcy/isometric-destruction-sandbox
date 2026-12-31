using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using DestructionSandbox.Voxel;
using Godot;

namespace DestructionSandbox.VFX;

/// <summary>
/// Procedural 3D cubic-voxel Seismic Ravine chasm (-5.25m deep below Y=0):
///  - Builds true 1:1:1 square micro-voxel courses (0.25m x 0.25m x 0.25m — ZERO stretched vertical strips!)
///    matching <see cref="EarthquakeMath.EvaluateZigzagOffset"/> on the exact voxel grid.
///  - Samples the active map &amp; lighting mood ground palette (cool blue-grey studio concrete, warm golden concrete,
///    dark holodeck obsidian, forest grass/soil/stone, or castle masonry) so the carved ravine matches the ground seamlessly!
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
    private Color _surfaceColor;
    private Color _subLayerColor;
    private Color _deepRockColor;

    public void Initialize(Vector3 center, Vector3 faultDir, float halfLen, float maxHalfWidth, float seed)
    {
        Name = "EarthquakeVoxelRavine";
        _halfLen = halfLen;
        _maxHalfWidth = maxHalfWidth;
        _seed = seed;

        ResolveGroundPalette(out _surfaceColor, out _subLayerColor, out _deepRockColor);

        Vector2 d2 = new(faultDir.X, faultDir.Z);
        if (d2.LengthSquared() < 1e-6f) d2 = Vector2.Right;
        d2 = d2.Normalized();
        Vector3 dir3 = new(d2.X, 0f, d2.Y);
        Vector3 perp3 = new(-d2.Y, 0f, d2.X);

        Position = new Vector3(center.X, 0f, center.Z);
        Basis = new Basis(dir3, Vector3.Up, perp3);

        BuildCubicVoxelWalls();
        BuildAbyssFloorAndParticles();
        SetOpenFraction(0.01f, isClosing: false);
    }

    private static void ResolveGroundPalette(out Color surface, out Color subLayer, out Color deepRock)
    {
        var services = SandboxServices.Instance;
        SandboxMapKind map = services?.ActiveMap ?? SandboxMapKind.StudioCity;
        LightingPresetKind mood = services?.Catalog?.Atmosphere?.LightingPreset ?? LightingPresetKind.DaylightPhotoStudio;

        if (map == SandboxMapKind.ForestValley)
        {
            surface = new Color(0.32f, 0.56f, 0.24f);   // Lush grass turf matching ForestValley GrassTop
            subLayer = new Color(0.41f, 0.29f, 0.19f);  // Rich brown DirtSoil strata
            deepRock = new Color(0.28f, 0.30f, 0.33f);  // Cool grey bedrock beneath soil
            return;
        }
        if (map == SandboxMapKind.StoneCastle)
        {
            surface = new Color(0.54f, 0.56f, 0.54f);   // Weathered castle flagstone
            subLayer = new Color(0.39f, 0.41f, 0.43f);  // Cut granite blocks
            deepRock = new Color(0.20f, 0.22f, 0.25f);  // Deep dark fortress bedrock
            return;
        }

        // StudioCity / GlassSkyscraper / Showcase Arena: match exact TestbedPlate concrete deck color!
        switch (mood)
        {
            case LightingPresetKind.GoldenHourCinematic:
                surface = new Color(0.74f, 0.70f, 0.65f);
                subLayer = new Color(0.56f, 0.53f, 0.50f);
                deepRock = new Color(0.30f, 0.29f, 0.28f);
                break;
            case LightingPresetKind.DarkHolodeck:
                surface = new Color(0.11f, 0.13f, 0.17f);
                subLayer = new Color(0.08f, 0.10f, 0.13f);
                deepRock = new Color(0.04f, 0.05f, 0.07f);
                break;
            default: // DaylightPhotoStudio: cool architectural blue-grey concrete (matches u_deck_tint 0.73, 0.77, 0.81)
                surface = new Color(0.71f, 0.75f, 0.79f);
                subLayer = new Color(0.54f, 0.58f, 0.63f);
                deepRock = new Color(0.27f, 0.30f, 0.35f);
                break;
        }
    }

    private void BuildCubicVoxelWalls()
    {
        _leftWallRoot = new Node3D { Name = "RavineLeftVoxelWall" };
        _rightWallRoot = new Node3D { Name = "RavineRightVoxelWall" };
        AddChild(_leftWallRoot);
        AddChild(_rightWallRoot);

        var wallMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.86f,
            Metallic = 0.03f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        var leftSt = new SurfaceTool();
        leftSt.Begin(Mesh.PrimitiveType.Triangles);
        var rightSt = new SurfaceTool();
        rightSt.Begin(Mesh.PrimitiveType.Triangles);

        // Exact 1:1:1 CUBIC VOXEL GRID (0.25m x 0.25m x 0.25m) — zero stretched vertical rectangles!
        const float vox = 0.25f;
        int numCols = (int)MathF.Ceiling((_halfLen * 2.0f) / vox);
        int numRows = (int)MathF.Ceiling(EarthquakeMath.RavineDepthMeters / vox); // 21 square courses down to -5.25m

        // Precompute exact cubic-stepped face Z for every (col, row) so neighbor step side-faces are sealed crisply!
        float[,] leftZ = new float[numCols, numRows];
        float[,] rightZ = new float[numCols, numRows];
        bool[] colActive = new bool[numCols];

        for (int c = 0; c < numCols; c++)
        {
            float midA = -_halfLen + (c + 0.5f) * vox;
            float peakHalfW = EarthquakeMath.EvaluateHalfWidthAt(midA, _halfLen, _maxHalfWidth);
            if (peakHalfW <= 0.04f) continue;

            colActive[c] = true;
            float zig = EarthquakeMath.EvaluateZigzagOffset(midA, _seed);
            float taperDelta = peakHalfW - _maxHalfWidth;

            for (int r = 0; r < numRows; r++)
            {
                // Natural jagged voxel cliff stepping: steps inward 1 voxel every ~3-4 courses with deterministic rock ledges
                int h = (c * 73856093) ^ (r * 19349663) ^ (int)(_seed * 997f);
                int baseStep = r / 4; // 0..5 voxel cubes inward from top to bottom
                int ledgeNudge = (r >= 2 && (h & 7) == 0) ? 1 : 0;
                float inset = (baseStep + ledgeNudge) * vox;

                leftZ[c, r] = zig + taperDelta - inset;
                rightZ[c, r] = zig - taperDelta + inset;
            }
        }

        for (int c = 0; c < numCols; c++)
        {
            if (!colActive[c]) continue;
            float a0 = -_halfLen + c * vox;
            float a1 = a0 + vox;

            for (int r = 0; r < numRows; r++)
            {
                float yTop = -r * vox;
                float yBot = -(r + 1) * vox;

                // Ground-matched per-voxel cube color (blends smoothly from exact ground surface -> sub-layer -> deep rock)
                Color baseCol;
                if (r <= 1)
                    baseCol = _surfaceColor;
                else if (r <= 7)
                    baseCol = _surfaceColor.Lerp(_subLayerColor, (r - 1) / 6.0f);
                else
                    baseCol = _subLayerColor.Lerp(_deepRockColor, Math.Clamp((r - 7) / 13.0f, 0f, 1f));

                // Crisp per-cube micro-variation (like individual poured concrete / stone blocks) + depth ambient darkening
                int h = (c * 374761393) ^ (r * 668265263) ^ (int)(_seed * 409f);
                float cubeVar = 0.93f + ((h & 15) / 15.0f) * 0.14f;
                float depthAo = 1.0f - (r / (float)numRows) * 0.42f;
                Color frontCol = ScaleColor(baseCol, cubeVar * depthAo * 0.90f);
                Color sideCol = ScaleColor(baseCol, cubeVar * depthAo * 0.78f);
                Color topCol = ScaleColor(baseCol, cubeVar * depthAo * 1.06f);

                // --- LEFT WALL (+Z side, facing -Z) ---
                float zl = leftZ[c, r];
                // 1) Square 0.25x0.25 front face of this voxel cube
                AddQuad(leftSt,
                    new Vector3(a0, yTop, zl),
                    new Vector3(a1, yTop, zl),
                    new Vector3(a1, yBot, zl),
                    new Vector3(a0, yBot, zl),
                    Vector3.Forward, frontCol);

                // 2) Top horizontal 0.25x0.25 ledge face whenever this voxel juts out further than the voxel above it
                float zlAbove = r > 0 ? leftZ[c, r - 1] : zl + vox;
                if (r > 0 && zl < zlAbove - 0.01f)
                {
                    AddQuad(leftSt,
                        new Vector3(a0, yTop, zl),
                        new Vector3(a1, yTop, zl),
                        new Vector3(a1, yTop, zlAbove),
                        new Vector3(a0, yTop, zlAbove),
                        Vector3.Up, topCol);
                }

                // 3) Side step faces against adjacent columns (c-1 and c+1) so jagged turns are 100% crisp 3D cubes!
                if (c > 0 && colActive[c - 1] && leftZ[c - 1, r] > zl + 0.01f)
                {
                    float zn = leftZ[c - 1, r];
                    AddQuad(leftSt,
                        new Vector3(a0, yTop, zn),
                        new Vector3(a0, yTop, zl),
                        new Vector3(a0, yBot, zl),
                        new Vector3(a0, yBot, zn),
                        Vector3.Left, sideCol);
                }
                if (c + 1 < numCols && colActive[c + 1] && leftZ[c + 1, r] > zl + 0.01f)
                {
                    float zn = leftZ[c + 1, r];
                    AddQuad(leftSt,
                        new Vector3(a1, yTop, zl),
                        new Vector3(a1, yTop, zn),
                        new Vector3(a1, yBot, zn),
                        new Vector3(a1, yBot, zl),
                        Vector3.Right, sideCol);
                }

                // --- RIGHT WALL (-Z side, facing +Z) ---
                float zr = rightZ[c, r];
                AddQuad(rightSt,
                    new Vector3(a1, yTop, zr),
                    new Vector3(a0, yTop, zr),
                    new Vector3(a0, yBot, zr),
                    new Vector3(a1, yBot, zr),
                    Vector3.Back, frontCol);

                float zrAbove = r > 0 ? rightZ[c, r - 1] : zr - vox;
                if (r > 0 && zr > zrAbove + 0.01f)
                {
                    AddQuad(rightSt,
                        new Vector3(a0, yTop, zrAbove),
                        new Vector3(a1, yTop, zrAbove),
                        new Vector3(a1, yTop, zr),
                        new Vector3(a0, yTop, zr),
                        Vector3.Up, topCol);
                }

                if (c > 0 && colActive[c - 1] && rightZ[c - 1, r] < zr - 0.01f)
                {
                    float zn = rightZ[c - 1, r];
                    AddQuad(rightSt,
                        new Vector3(a0, yTop, zr),
                        new Vector3(a0, yTop, zn),
                        new Vector3(a0, yBot, zn),
                        new Vector3(a0, yBot, zr),
                        Vector3.Left, sideCol);
                }
                if (c + 1 < numCols && colActive[c + 1] && rightZ[c + 1, r] < zr - 0.01f)
                {
                    float zn = rightZ[c + 1, r];
                    AddQuad(rightSt,
                        new Vector3(a1, yTop, zn),
                        new Vector3(a1, yTop, zr),
                        new Vector3(a1, yBot, zr),
                        new Vector3(a1, yBot, zn),
                        Vector3.Right, sideCol);
                }
            }
        }

        _leftWallRoot.AddChild(new MeshInstance3D
        {
            Name = "LeftCubicVoxelWall",
            Mesh = leftSt.Commit(),
            MaterialOverride = wallMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });
        _rightWallRoot.AddChild(new MeshInstance3D
        {
            Name = "RightCubicVoxelWall",
            Mesh = rightSt.Commit(),
            MaterialOverride = wallMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        });
    }

    private void BuildAbyssFloorAndParticles()
    {
        float depth = EarthquakeMath.RavineDepthMeters;

        var abyssMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = ScaleColor(_deepRockColor, 0.28f)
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

        // Ground-matched seismic dust rising along the tearing fault line
        var dustMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var dustGrad = new Gradient();
        dustGrad.SetOffset(0, 0.0f);
        dustGrad.SetColor(0, new Color(_surfaceColor.R, _surfaceColor.G, _surfaceColor.B, 0.54f));
        dustGrad.SetOffset(1, 0.65f);
        dustGrad.SetColor(1, new Color(_subLayerColor.R, _subLayerColor.G, _subLayerColor.B, 0.26f));
        dustGrad.AddPoint(1.0f, new Color(_subLayerColor.R, _subLayerColor.G, _subLayerColor.B, 0.0f));

        _rimDust = new CpuParticles3D
        {
            Name = "RavineSeismicDust",
            Amount = 160,
            Lifetime = 2.6f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new SphereMesh { Radius = 0.22f, Height = 0.44f, RadialSegments = 8, Rings = 5, Material = dustMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(_halfLen * 0.92f, 0.22f, 1.20f),
            Direction = Vector3.Up,
            Spread = 38f,
            Gravity = new Vector3(0f, 0.45f, 0f),
            InitialVelocityMin = 1.2f,
            InitialVelocityMax = 3.6f,
            ScaleAmountMin = 0.7f,
            ScaleAmountMax = 2.0f,
            ColorRamp = dustGrad,
            Position = new Vector3(0f, 0.12f, 0f)
        };
        AddChild(_rimDust);

        // Jumping ground-colored square voxel pebbles bouncing out of the seismic fissure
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
            EmissionBoxExtents = new Vector3(_halfLen * 0.88f, 0.15f, 1.10f),
            Direction = Vector3.Up,
            Spread = 48f,
            Gravity = new Vector3(0f, -12.5f, 0f),
            InitialVelocityMin = 3.5f,
            InitialVelocityMax = 8.2f,
            ScaleAmountMin = 0.55f,
            ScaleAmountMax = 1.40f,
            Color = _subLayerColor,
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

        bool grinding = (f > 0.04f && f < 0.98f) || isClosing;
        _rimDust.Emitting = grinding;
        _pebbleSpray.Emitting = grinding;
    }

    private static Color ScaleColor(Color c, float s) =>
        new(Math.Clamp(c.R * s, 0f, 1f), Math.Clamp(c.G * s, 0f, 1f), Math.Clamp(c.B * s, 0f, 1f));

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
