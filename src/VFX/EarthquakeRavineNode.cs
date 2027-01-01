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
///    with clean monotonic geological terrace steps and deep canyon ambient occlusion (ZERO bright neon flecks!).
///  - Samples the active map &amp; lighting mood ground palette (cool architectural studio concrete, warm golden concrete,
///    dark holodeck obsidian, forest grass/soil/stone, or castle masonry) so the ravine matches the ground seamlessly.
///  - Physically slides open (0 -> 3.5m wide) and slides back shut (3.5m -> 0) as the quake closes &amp; restores.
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

    private Color _groundColor;

    public void Initialize(Vector3 center, Vector3 faultDir, float halfLen, float maxHalfWidth, float seed)
    {
        Name = "EarthquakeVoxelRavine";
        _halfLen = halfLen;
        _maxHalfWidth = maxHalfWidth;
        _seed = seed;

        ResolveGroundPalette(out _groundColor, out _surfaceColor, out _subLayerColor, out _deepRockColor);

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

    private static void ResolveGroundPalette(out Color unifiedWall, out Color surface, out Color subLayer, out Color deepRock)
    {
        var services = SandboxServices.Instance;
        SandboxMapKind map = services?.ActiveMap ?? SandboxMapKind.StudioCity;
        LightingPresetKind mood = services?.Catalog?.Atmosphere?.LightingPreset ?? LightingPresetKind.DaylightPhotoStudio;

        if (map == SandboxMapKind.ForestValley)
        {
            unifiedWall = new Color(0.35f, 0.27f, 0.19f); // Single cohesive earthy soil-bedrock tone
            surface = new Color(0.28f, 0.48f, 0.21f);
            subLayer = unifiedWall;
            deepRock = ScaleColor(unifiedWall, 0.42f);
            return;
        }
        if (map == SandboxMapKind.StoneCastle)
        {
            unifiedWall = new Color(0.41f, 0.43f, 0.44f); // Single cohesive castle limestone tone
            surface = unifiedWall;
            subLayer = ScaleColor(unifiedWall, 0.80f);
            deepRock = ScaleColor(unifiedWall, 0.36f);
            return;
        }

        // StudioCity / GlassSkyscraper / Showcase Arena: ONE clean cohesive ground-matched concrete color!
        switch (mood)
        {
            case LightingPresetKind.GoldenHourCinematic:
                unifiedWall = new Color(0.57f, 0.54f, 0.50f);
                break;
            case LightingPresetKind.DarkHolodeck:
                unifiedWall = new Color(0.11f, 0.13f, 0.16f);
                break;
            default: // DaylightPhotoStudio: exact architectural concrete grey matching TestbedPlate
                unifiedWall = new Color(0.56f, 0.59f, 0.63f);
                break;
        }

        surface = unifiedWall;
        subLayer = ScaleColor(unifiedWall, 0.78f);
        deepRock = ScaleColor(unifiedWall, 0.32f);
    }

    private void BuildCubicVoxelWalls()
    {
        _leftWallRoot = new Node3D { Name = "RavineLeftVoxelWall" };
        _rightWallRoot = new Node3D { Name = "RavineRightVoxelWall" };
        AddChild(_leftWallRoot);
        AddChild(_rightWallRoot);

        // Unshaded matte vertex-colored concrete/bedrock: ONE cohesive ground color smoothly shaded into depth
        // with ZERO multi-color sunlight/sky blotches and ZERO neon specular bloom!
        var wallMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        var leftSt = new SurfaceTool();
        leftSt.Begin(Mesh.PrimitiveType.Triangles);
        var rightSt = new SurfaceTool();
        rightSt.Begin(Mesh.PrimitiveType.Triangles);

        // Exact 1:1:1 CUBIC VOXEL GRID (0.25m x 0.25m x 0.25m) — zero vertical stretching!
        const float vox = 0.25f;
        const float topStartY = -0.025f; // Safely below ConcreteCoreMesh (Y=0) & HoloField (Y=-0.008) — zero z-fighting!
        int numCols = (int)MathF.Ceiling((_halfLen * 2.0f) / vox);
        int numRows = (int)MathF.Ceiling(EarthquakeMath.RavineDepthMeters / vox); // 21 square courses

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

            // Uniform monotonic geological terraces stepping gently inward with depth (zero noisy speckling!)
            for (int r = 0; r < numRows; r++)
            {
                int tierStep = r / 6; // Clean 0..3 voxel terrace steps from top rim to abyss floor
                float inset = tierStep * vox;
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
                float yTop = topStartY - r * vox;
                float yBot = topStartY - (r + 1) * vox;

                // Single cohesive ground-matched color smoothly darkening into deep canyon shadow (ZERO multi-color noise!)
                float depthFrac = r / (float)numRows;
                float depthShade = Mathf.Lerp(0.92f, 0.22f, MathF.Pow(depthFrac, 1.15f));

                Color frontCol = ScaleColor(_groundColor, depthShade * 0.96f);
                Color sideCol = ScaleColor(_groundColor, depthShade * 0.85f);
                Color topLedgeCol = ScaleColor(_groundColor, depthShade * 0.89f);

                // --- LEFT WALL (+Z side, facing -Z) ---
                float zl = leftZ[c, r];
                AddQuad(leftSt,
                    new Vector3(a0, yTop, zl),
                    new Vector3(a1, yTop, zl),
                    new Vector3(a1, yBot, zl),
                    new Vector3(a0, yBot, zl),
                    Vector3.Forward, frontCol);

                if (r > 0 && zl < leftZ[c, r - 1] - 0.01f)
                {
                    float zlAbove = leftZ[c, r - 1];
                    AddQuad(leftSt,
                        new Vector3(a0, yTop, zl),
                        new Vector3(a1, yTop, zl),
                        new Vector3(a1, yTop, zlAbove),
                        new Vector3(a0, yTop, zlAbove),
                        Vector3.Up, topLedgeCol);
                }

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

                if (r > 0 && zr > rightZ[c, r - 1] + 0.01f)
                {
                    float zrAbove = rightZ[c, r - 1];
                    AddQuad(rightSt,
                        new Vector3(a0, yTop, zrAbove),
                        new Vector3(a1, yTop, zrAbove),
                        new Vector3(a1, yTop, zr),
                        new Vector3(a0, yTop, zr),
                        Vector3.Up, topLedgeCol);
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

        // Solid Jolt canyon side-wall colliders moving with the chasm walls so fallen buildings stay cleanly inside!
        float wallH = EarthquakeMath.RavineDepthMeters + 0.5f;
        var leftColBody = new StaticBody3D
        {
            Name = "LeftChasmWallCollider",
            CollisionLayer = 1,
            CollisionMask = 0,
            Position = new Vector3(0f, -wallH * 0.5f - 0.12f, 0.75f)
        };
        leftColBody.AddChild(new CollisionShape3D
        {
            Shape = new BoxShape3D { Size = new Vector3(_halfLen * 2.0f, wallH, 1.5f) }
        });
        _leftWallRoot.AddChild(leftColBody);

        var rightColBody = new StaticBody3D
        {
            Name = "RightChasmWallCollider",
            CollisionLayer = 1,
            CollisionMask = 0,
            Position = new Vector3(0f, -wallH * 0.5f - 0.12f, -0.75f)
        };
        rightColBody.AddChild(new CollisionShape3D
        {
            Shape = new BoxShape3D { Size = new Vector3(_halfLen * 2.0f, wallH, 1.5f) }
        });
        _rightWallRoot.AddChild(rightColBody);
    }

    private void BuildAbyssFloorAndParticles()
    {
        float depth = EarthquakeMath.RavineDepthMeters;

        var abyssMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = ScaleColor(_groundColor, 0.18f)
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

        var dustMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var dustGrad = new Gradient();
        dustGrad.SetOffset(0, 0.0f);
        dustGrad.SetColor(0, new Color(_surfaceColor.R, _surfaceColor.G, _surfaceColor.B, 0.48f));
        dustGrad.SetOffset(1, 0.65f);
        dustGrad.SetColor(1, new Color(_subLayerColor.R, _subLayerColor.G, _subLayerColor.B, 0.22f));
        dustGrad.AddPoint(1.0f, new Color(_subLayerColor.R, _subLayerColor.G, _subLayerColor.B, 0.0f));

        _rimDust = new CpuParticles3D
        {
            Name = "RavineSeismicDust",
            Amount = 140,
            Lifetime = 2.4f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new SphereMesh { Radius = 0.22f, Height = 0.44f, RadialSegments = 8, Rings = 5, Material = dustMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(_halfLen * 0.92f, 0.20f, 1.15f),
            Direction = Vector3.Up,
            Spread = 36f,
            Gravity = new Vector3(0f, 0.42f, 0f),
            InitialVelocityMin = 1.1f,
            InitialVelocityMax = 3.2f,
            ScaleAmountMin = 0.7f,
            ScaleAmountMax = 1.9f,
            ColorRamp = dustGrad,
            Position = new Vector3(0f, 0.12f, 0f)
        };
        AddChild(_rimDust);

        var pebbleMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true
        };
        _pebbleSpray = new CpuParticles3D
        {
            Name = "RavineRockPebbles",
            Amount = 96,
            Lifetime = 1.4f,
            Emitting = true,
            LocalCoords = true,
            Mesh = new BoxMesh { Size = new Vector3(0.14f, 0.14f, 0.14f), Material = pebbleMat },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(_halfLen * 0.88f, 0.15f, 1.05f),
            Direction = Vector3.Up,
            Spread = 45f,
            Gravity = new Vector3(0f, -12.5f, 0f),
            InitialVelocityMin = 3.4f,
            InitialVelocityMax = 7.8f,
            ScaleAmountMin = 0.55f,
            ScaleAmountMax = 1.35f,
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
