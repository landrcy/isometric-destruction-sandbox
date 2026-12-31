using System;
using Godot;

namespace DestructionSandbox.Elemental;

/// <summary>
/// Lightweight GPU-instanced material-colored fracture dust particle pool.
/// Emits subtle, crisp matte dust motes and soft puffs right along broken voxel seams
/// and detached chunk perimeters, colored accurately to each fractured material
/// (terracotta Brick, pale Concrete, warm Cedar sawdust, frosty Glass mist, charcoal Ash, Steel).
/// Each particle translates with its own real physical velocity (zero sliding texture artifacts!)
/// and cleanly hides/rewinds whenever Time Rewind scrubs earlier than its spawn timestamp.
/// </summary>
public sealed partial class FractureDustSystem : Node3D
{
    private const int Capacity = 2400;

    private struct DustMote
    {
        public bool Active;
        public Vector3 Position;
        public Vector3 Velocity;
        public Color BaseColor;
        public float SpawnSimTime;
        public float Age;
        public float Lifetime;
        public float StartSize;
        public float EndSize;
        public float GravityScale;
        public float WindDrag;
        public float BaseAlpha;
        public float Roll;
        public float RollSpeed;
    }

    private readonly DustMote[] _motes = new DustMote[Capacity];
    private readonly Random _rng = new(9021);
    private int _writeCursor;
    private int _activeCount;

    private MultiMeshInstance3D _mmi = null!;
    private MultiMesh _mm = null!;

    public int ActiveCount => _activeCount;

    public override void _Ready()
    {
        Name = "FractureDustSystem";
        BuildMultiMesh();
    }

    private void BuildMultiMesh()
    {
        // Soft radial matte dust puff texture (64x64 procedural alpha gradient — ZERO scrolling texture!)
        var img = Image.CreateEmpty(64, 64, false, Image.Format.Rgba8);
        for (int y = 0; y < 64; y++)
        {
            float dy = (y + 0.5f) / 32.0f - 1.0f;
            for (int x = 0; x < 64; x++)
            {
                float dx = (x + 0.5f) / 32.0f - 1.0f;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                float soft = Math.Clamp(1.0f - r, 0f, 1f);
                // Smooth soft-edged dusty mote (crisp inner grain + feather-soft outer halo)
                float a = soft * soft * (0.75f + 0.25f * soft);
                img.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
        }
        var tex = ImageTexture.CreateFromImage(img);

        var mat = new StandardMaterial3D
        {
            AlbedoTexture = tex,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
            BillboardKeepScale = true,
            VertexColorUseAsAlbedo = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.PerVertex,
            Roughness = 0.96f,
            Metallic = 0.0f,
            NoDepthTest = false,
            RenderPriority = 4
        };

        var quad = new QuadMesh
        {
            Size = new Vector2(1.0f, 1.0f),
            Material = mat
        };

        _mm = new MultiMesh
        {
            Mesh = quad,
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            InstanceCount = Capacity,
            VisibleInstanceCount = 0
        };

        _mmi = new MultiMeshInstance3D
        {
            Name = "FractureDustMultiMesh",
            Multimesh = _mm,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            ExtraCullMargin = 200.0f,
            Visible = false
        };
        AddChild(_mmi);
    }

    public void ClearAll()
    {
        for (int i = 0; i < Capacity; i++)
            _motes[i].Active = false;
        _activeCount = 0;
        if (_mm != null)
            _mm.VisibleInstanceCount = 0;
        if (_mmi != null)
            _mmi.Visible = false;
    }

    /// <summary>
    /// Emits subtle, material-tinted dust motes &amp; soft micro-puffs around a newly broken voxel or chunk edge.
    /// </summary>
    public void SpawnBreakDust(
        Vector3 worldPos,
        Vector3 surfaceNormal,
        Color dustTint,
        int count,
        float simTime,
        float spreadRadius = 0.24f,
        float speedScale = 1.0f)
    {
        if (count <= 0 || _mm == null)
            return;

        Vector3 n = surfaceNormal.LengthSquared() > 1e-4f ? surfaceNormal.Normalized() : Vector3.Up;
        int clampedCount = Math.Clamp(count, 1, 24);

        for (int i = 0; i < clampedCount; i++)
        {
            float r1 = (float)_rng.NextDouble();
            float r2 = (float)_rng.NextDouble();
            float r3 = (float)_rng.NextDouble();
            float r4 = (float)_rng.NextDouble();

            // Uniform offset right around the fracture seam / detached chunk perimeter
            Vector3 randDir = new Vector3(r1 * 2f - 1f, r2 * 2f - 1f, r3 * 2f - 1f);
            if (randDir.LengthSquared() > 1e-4f)
                randDir = randDir.Normalized();
            else
                randDir = Vector3.Up;

            Vector3 spawnPos = worldPos + randDir * (spreadRadius * (0.25f + 0.75f * r4));
            if (spawnPos.Y < 0.04f)
                spawnPos.Y = 0.04f;

            // Gentle outward pop biased slightly along fracture normal + soft lift
            Vector3 popDir = (randDir * 0.65f + n * 0.45f + Vector3.Up * 0.28f).Normalized();
            float popSpeed = (0.35f + 0.95f * (float)_rng.NextDouble()) * Math.Clamp(speedScale, 0.35f, 2.2f);

            // Mix of tiny crisp grit specks (55%) and slight soft dust wisps (45%)
            bool isWisp = (i & 1) == 0;
            float startSize = isWisp
                ? (0.09f + 0.09f * (float)_rng.NextDouble())
                : (0.045f + 0.045f * (float)_rng.NextDouble());
            float endSize = isWisp
                ? startSize * (2.1f + 0.8f * (float)_rng.NextDouble())
                : startSize * 1.15f;

            // Subtle natural brightness variation around the exact material dust color
            float shade = 0.88f + 0.24f * (float)_rng.NextDouble();
            Color moteColor = new Color(
                Math.Clamp(dustTint.R * shade, 0.04f, 1.0f),
                Math.Clamp(dustTint.G * shade, 0.04f, 1.0f),
                Math.Clamp(dustTint.B * shade, 0.04f, 1.0f),
                1.0f);

            _motes[_writeCursor] = new DustMote
            {
                Active = true,
                Position = spawnPos,
                Velocity = popDir * popSpeed,
                BaseColor = moteColor,
                SpawnSimTime = simTime,
                Age = 0f,
                Lifetime = isWisp ? (1.15f + 0.95f * (float)_rng.NextDouble()) : (0.70f + 0.65f * (float)_rng.NextDouble()),
                StartSize = startSize,
                EndSize = endSize,
                GravityScale = isWisp ? 0.06f : 0.34f,
                WindDrag = isWisp ? (0.16f + 0.14f * (float)_rng.NextDouble()) : 0.06f,
                BaseAlpha = isWisp ? 0.34f : 0.56f,
                Roll = (float)_rng.NextDouble() * MathF.Tau,
                RollSpeed = ((float)_rng.NextDouble() * 2f - 1f) * 1.4f
            };
            _writeCursor = (_writeCursor + 1) % Capacity;
        }
    }

    public void Tick(float dt, float simTime, Vector3 windVec, bool isRewinding)
    {
        if (_mm == null || _mmi == null)
            return;

        float drag = MathF.Exp(-2.35f * MathF.Max(0f, dt));
        int visibleIdx = 0;

        for (int i = 0; i < Capacity; i++)
        {
            if (!_motes[i].Active)
                continue;

            ref DustMote m = ref _motes[i];

            if (isRewinding)
            {
                if (simTime < m.SpawnSimTime)
                {
                    m.Active = false;
                    continue;
                }
                m.Age = MathF.Max(0f, simTime - m.SpawnSimTime);
            }
            else
            {
                m.Age += dt;
                if (m.Age >= m.Lifetime)
                {
                    m.Active = false;
                    continue;
                }

                // Smooth drag + gentle wind drift + subtle gravity settling
                m.Velocity *= drag;
                m.Velocity.X += (windVec.X * m.WindDrag - m.Velocity.X * 0.15f) * dt;
                m.Velocity.Z += (windVec.Z * m.WindDrag - m.Velocity.Z * 0.15f) * dt;
                m.Velocity.Y -= 9.8f * m.GravityScale * dt;
                m.Position += m.Velocity * dt;
                if (m.Position.Y < 0.025f)
                {
                    m.Position.Y = 0.025f;
                    m.Velocity.Y = 0f;
                    m.Velocity.X *= 0.72f;
                    m.Velocity.Z *= 0.72f;
                }
                m.Roll += m.RollSpeed * dt;
            }

            float u = Math.Clamp(m.Age / MathF.Max(0.05f, m.Lifetime), 0f, 1f);
            float easeOut = 1f - (1f - u) * (1f - u);
            float size = m.StartSize + (m.EndSize - m.StartSize) * easeOut;

            // Quick crisp pop-in (first 8%) followed by smooth natural fade-out
            float fadeIn = u < 0.08f ? (u / 0.08f) : 1f;
            float fadeOut = (1f - u) * (1f - u * 0.35f);
            float alpha = m.BaseAlpha * fadeIn * fadeOut;
            if (alpha <= 0.008f)
                continue;

            var xform = new Transform3D(Basis.FromScale(new Vector3(size, size, size)), m.Position);
            _mm.SetInstanceTransform(visibleIdx, xform);
            _mm.SetInstanceColor(visibleIdx, new Color(m.BaseColor.R, m.BaseColor.G, m.BaseColor.B, alpha));
            visibleIdx++;
        }

        _activeCount = visibleIdx;
        _mm.VisibleInstanceCount = visibleIdx;
        _mmi.Visible = visibleIdx > 0;
    }
}
