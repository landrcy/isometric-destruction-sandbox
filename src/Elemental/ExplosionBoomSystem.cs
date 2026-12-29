using System;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;
using SysVec3 = System.Numerics.Vector3;

namespace DestructionSandbox.Elemental;

/// <summary>
/// Hollywood "BOOM!" Explosion VFX Engine owned by <see cref="ElementalFireEngine"/>.
/// Synchronizes 6 high-impact cinema detonation layers per blast:
///   1. Blinding HDR incandescent plasma core flash sphere (0.28s, AgX bloom)
///   2. True screen-space air-refraction hemispherical shockwave dome (blast_shockwave.gdshader, 0.42s)
///   3. 75-92 high-velocity bouncing glowing molten ballistic spark streaks (16-40 m/s, ground bounce)
///   4. 15-18 flaming arcing cinder projectiles injecting volumetric smoke trails into PyroVolumeCore
///   5. Radial ground-hugging shock-dust collar injected along Y=0.2..2.0m
///   6. Intense dynamic OmniLight3D blast flash (energy 24.0, range 34m, 0.45s decay)
/// Zero PhysicsInterpolation warnings and clean rewind hiding/reset.
/// </summary>
public sealed partial class ExplosionBoomSystem : Node3D
{
    private const string ShockwaveShaderPath = "res://assets/shaders/blast_shockwave.gdshader";

    private const int MaxActiveDomes = 8;
    private const int MaxActivePlasmaCores = 8;
    private const int MaxActiveBlastLights = 4;
    private const int MaxBallisticSparks = 1024;
    private const int MaxFlamingCinders = 128;

    private struct ShockwaveInstance
    {
        public MeshInstance3D Node;
        public Vector3 Origin;
        public float MaxRadius;
        public float ElapsedSec;
        public float DurationSec;
        public float Strength;
        public bool Active;
    }

    private struct PlasmaCoreInstance
    {
        public MeshInstance3D Node;
        public Vector3 Origin;
        public float MaxRadius;
        public float ElapsedSec;
        public float DurationSec;
        public bool Active;
    }

    private struct BlastLightInstance
    {
        public OmniLight3D Light;
        public Vector3 Origin;
        public float PeakEnergy;
        public float PeakRange;
        public float ElapsedSec;
        public float DurationSec;
        public bool Active;
    }

    private struct BallisticSpark
    {
        public Vector3 Pos;
        public Vector3 Vel;
        public float Age;
        public float Life;
        public float Thickness;
        public float Intensity;
        public bool IsCinderHead;
        public bool Active;
    }

    private struct FlamingCinder
    {
        public Vector3 Pos;
        public Vector3 Vel;
        public float Age;
        public float Life;
        public float TrailTimer;
        public bool Active;
    }

    private readonly ShockwaveInstance[] _domes = new ShockwaveInstance[MaxActiveDomes];
    private readonly PlasmaCoreInstance[] _plasmaCores = new PlasmaCoreInstance[MaxActivePlasmaCores];
    private readonly BlastLightInstance[] _blastLights = new BlastLightInstance[MaxActiveBlastLights];
    private readonly BallisticSpark[] _sparks = new BallisticSpark[MaxBallisticSparks];
    private readonly FlamingCinder[] _cinders = new FlamingCinder[MaxFlamingCinders];

    private MultiMeshInstance3D _sparkMeshNode = null!;
    private MultiMesh _sparkMultiMesh = null!;
    private ShaderMaterial? _shockwaveMat;
    private ShaderMaterial? _plasmaMat;

    private int _domeCursor;
    private int _plasmaCursor;
    private int _lightCursor;
    private int _sparkCursor;
    private int _cinderCursor;
    private int _activeSparkCount;
    private int _activeCinderCount;
    private bool _allowDynamicLights = true;
    private float _sparkBudgetScale = 1.0f;
    private uint _rngState = 0x5F3759DFu;

    public bool HasActiveEffects => _activeSparkCount > 0 || _activeCinderCount > 0 || HasActiveDomesOrFlashes();

    public override void _Ready()
    {
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        BuildShockwavePool();
        BuildPlasmaCorePool();
        BuildBlastLightPool();
        BuildBallisticSparkPool();
    }

    public void ApplyQualityPreset(QualityPreset preset, bool governorThrottled)
    {
        _allowDynamicLights = preset.MaxDynamicFireLights > 0;
        _sparkBudgetScale = preset.Tier switch
        {
            QualityTier.Low => 0.45f,
            QualityTier.Medium => 0.72f,
            QualityTier.High => 1.00f,
            QualityTier.Ultra => 1.25f,
            _ => 1.0f
        };
        if (governorThrottled)
            _sparkBudgetScale *= 0.72f;

        if (!_allowDynamicLights)
        {
            for (int i = 0; i < _blastLights.Length; i++)
            {
                _blastLights[i].Active = false;
                if (_blastLights[i].Light != null)
                    _blastLights[i].Light.Visible = false;
            }
        }
    }

    /// <summary>
    /// Fires the complete 6-layer Hollywood BOOM detonation sequence at <paramref name="worldPos"/>.
    /// </summary>
    public void SpawnBoom(Vector3 worldPos, float radius, float impulse, PyroVolumeCore? pyro)
    {
        float clampedRadius = Math.Clamp(radius, 0.95f, 12.0f);
        float sizeScale = Math.Clamp(clampedRadius / 2.2f, 0.45f, 1.0f);
        float impulseNorm = Math.Clamp(impulse / 420.0f, 0.35f, 2.2f);
        Vector3 groundAnchor = new(worldPos.X, MathF.Max(0.02f, worldPos.Y * 0.25f), worldPos.Z);
        Vector3 corePos = new(worldPos.X, MathF.Max(0.45f, worldPos.Y + 0.32f * sizeScale), worldPos.Z);

        // Layer 1: Blinding HDR incandescent plasma core flash sphere (0.28s)
        SpawnPlasmaCore(corePos, Math.Clamp(clampedRadius * 0.68f, 0.88f, 5.2f));

        // Layer 2: True screen-space air-refraction hemispherical shockwave dome (0.42s, radius * 2.45)
        SpawnShockwaveDome(
            new Vector3(worldPos.X, 0.0f, worldPos.Z),
            Math.Clamp(clampedRadius * 2.45f, 2.9f, 22.0f),
            Math.Clamp((0.85f + impulseNorm * 0.35f) * MathF.Pow(sizeScale, 0.6f), 0.48f, 1.65f)
        );

        // Layer 3: High-velocity bouncing glowing molten ballistic spark streaks (scaled cleanly for small dynamite blasts)
        int sparkCount = Math.Clamp((int)MathF.Round((76.0f + impulseNorm * 14.0f) * _sparkBudgetScale * sizeScale), 18, 112);
        for (int i = 0; i < sparkCount; i++)
        {
            Vector3 dir = RandomHemisphereDirection(minUp: 0.10f, maxUp: 0.90f);
            float speed = (16.0f + NextRand01() * 24.0f) * Math.Clamp(0.82f + impulseNorm * 0.22f, 0.65f, 1.35f) * (0.62f + 0.38f * sizeScale);
            Vector3 spawnPos = corePos + dir * (0.22f + NextRand01() * MathF.Min(1.8f, clampedRadius * 0.30f));
            float life = (0.52f + NextRand01() * 0.95f) * (0.55f + 0.45f * sizeScale);
            float thick = (0.095f + NextRand01() * 0.065f) * (0.72f + 0.28f * sizeScale);
            AddSpark(spawnPos, dir * speed, life, thick, 1.15f + NextRand01() * 0.65f, isCinderHead: false);
        }

        // Layer 4: Flaming arcing smoking cinder projectiles streaking outward (kept minimal on small dynamite sticks so smoke never swamps the breach)
        int cinderCount = Math.Clamp((int)MathF.Round((15.0f + impulseNorm * 2.5f) * MathF.Min(1.1f, _sparkBudgetScale) * sizeScale * sizeScale), 3, 20);
        for (int i = 0; i < cinderCount; i++)
        {
            Vector3 dir = RandomHemisphereDirection(minUp: 0.34f, maxUp: 0.88f);
            float speed = (13.0f + NextRand01() * 15.0f) * (0.58f + 0.42f * sizeScale);
            Vector3 spawnPos = corePos + dir * (0.32f + 0.28f * sizeScale);
            float life = (0.75f + NextRand01() * 0.95f) * (0.50f + 0.50f * sizeScale);
            AddCinder(spawnPos, dir * speed, life);
        }

        // Layer 5: Radial ground-hugging shock-dust collar injected directly into PyroVolumeCore
        pyro?.InjectShockDustCollar(new SysVec3(groundAnchor.X, 0.2f, groundAnchor.Z), clampedRadius, 1.72f * sizeScale * sizeScale);

        // Layer 6: Intense dynamic blast flash OmniLight3D
        if (_allowDynamicLights)
        {
            SpawnBlastLight(
                corePos + new Vector3(0f, 1.0f * sizeScale + 0.35f, 0f),
                peakEnergy: Math.Clamp((22.0f + impulseNorm * 4.5f) * (0.52f + 0.48f * sizeScale), 10.0f, 28.0f),
                peakRange: Math.Clamp((28.0f + clampedRadius * 1.1f) * (0.55f + 0.45f * sizeScale), 14.0f, 38.0f)
            );
        }
    }

    public bool Step(float dt, PyroVolumeCore? pyro, Camera3D? camera)
    {
        bool volumeTouched = false;
        if (dt <= 0f) return false;

        // 1. Update expanding screen-space air-refraction shockwave domes
        for (int i = 0; i < _domes.Length; i++)
        {
            if (!_domes[i].Active) continue;
            ref var d = ref _domes[i];
            d.ElapsedSec += dt;
            float prog = d.ElapsedSec / d.DurationSec;
            if (prog >= 1.0f)
            {
                d.Active = false;
                d.Node.Visible = false;
                continue;
            }

            // Supersonic fast initial punch ease-out
            float expandT = 1.0f - MathF.Pow(1.0f - prog, 2.35f);
            float r = Mathf.Lerp(1.0f, d.MaxRadius, expandT);
            d.Node.Visible = true;
            d.Node.GlobalPosition = d.Origin;
            d.Node.Scale = new Vector3(r, r * 0.86f, r);
            d.Node.SetInstanceShaderParameter("u_progress", prog);
            d.Node.SetInstanceShaderParameter("u_strength", d.Strength);
        }

        // 2. Update blinding HDR plasma core flash spheres
        for (int i = 0; i < _plasmaCores.Length; i++)
        {
            if (!_plasmaCores[i].Active) continue;
            ref var p = ref _plasmaCores[i];
            p.ElapsedSec += dt;
            float prog = p.ElapsedSec / p.DurationSec;
            if (prog >= 1.0f)
            {
                p.Active = false;
                p.Node.Visible = false;
                continue;
            }

            float expand = 1.0f - MathF.Pow(1.0f - prog, 2.8f);
            float r = Mathf.Lerp(0.55f, p.MaxRadius, expand);
            p.Node.Visible = true;
            p.Node.GlobalPosition = p.Origin + new Vector3(0f, prog * 1.65f, 0f);
            p.Node.Scale = new Vector3(r, r * (1.0f + prog * 0.25f), r);
            p.Node.SetInstanceShaderParameter("u_progress", prog);
        }

        // 3. Update intense dynamic blast flash OmniLights
        for (int i = 0; i < _blastLights.Length; i++)
        {
            if (!_blastLights[i].Active) continue;
            ref var bl = ref _blastLights[i];
            bl.ElapsedSec += dt;
            float prog = bl.ElapsedSec / bl.DurationSec;
            if (prog >= 1.0f || !_allowDynamicLights)
            {
                bl.Active = false;
                bl.Light.Visible = false;
                continue;
            }

            float decay = MathF.Pow(1.0f - prog, 2.15f);
            bl.Light.Visible = true;
            bl.Light.GlobalPosition = bl.Origin + new Vector3(0f, prog * 2.2f, 0f);
            bl.Light.LightEnergy = bl.PeakEnergy * decay;
            bl.Light.OmniRange = bl.PeakRange * (0.65f + 0.35f * (1.0f - prog));
            bl.Light.LightColor = new Color(
                1.0f,
                Math.Clamp(0.76f - prog * 0.36f, 0.38f, 0.85f),
                Math.Clamp(0.42f - prog * 0.34f, 0.06f, 0.50f)
            );
        }

        // 4. Simulate flaming smoking cinder projectiles & inject their 3D smoke arcs into PyroVolumeCore
        int liveCinders = 0;
        float cinderDrag = MathF.Exp(-0.48f * dt);
        for (int i = 0; i < _cinders.Length; i++)
        {
            if (!_cinders[i].Active) continue;
            ref var c = ref _cinders[i];
            c.Age += dt;
            if (c.Age >= c.Life)
            {
                c.Active = false;
                continue;
            }

            c.Vel *= cinderDrag;
            c.Vel.Y -= 19.5f * dt;
            c.Pos += c.Vel * dt;

            // Bounce flaming debris off concrete floor slab
            if (c.Pos.Y <= 0.08f && c.Vel.Y < 0f)
            {
                c.Pos.Y = 0.08f;
                c.Vel.Y = -c.Vel.Y * 0.38f;
                c.Vel.X *= 0.72f;
                c.Vel.Z *= 0.72f;
            }

            c.TrailTimer -= dt;
            if (c.TrailTimer <= 0f && pyro != null)
            {
                c.TrailTimer = 0.036f;
                float lifeLeft = 1.0f - (c.Age / c.Life);
                pyro.InjectCinderTrail(
                    new SysVec3(c.Pos.X, c.Pos.Y, c.Pos.Z),
                    heat: lifeLeft > 0.35f ? (1.85f * lifeLeft) : 0f,
                    smokeAmount: 0.42f * (0.35f + 0.65f * lifeLeft)
                );
                volumeTouched = true;
            }

            liveCinders++;
        }
        _activeCinderCount = liveCinders;

        // 5. Simulate bouncing glowing ballistic spark streaks + render velocity-aligned molten needles
        Vector3 camForward = camera != null ? -camera.GlobalTransform.Basis.Z.Normalized() : new Vector3(-0.577f, -0.577f, -0.577f);
        float sparkDrag = MathF.Exp(-0.82f * dt);
        int visibleInstances = 0;

        for (int i = 0; i < _sparks.Length; i++)
        {
            if (!_sparks[i].Active) continue;
            ref var s = ref _sparks[i];
            s.Age += dt;
            if (s.Age >= s.Life)
            {
                s.Active = false;
                continue;
            }

            s.Vel *= sparkDrag;
            s.Vel.Y -= 25.0f * dt;
            s.Pos += s.Vel * dt;

            // Ground bounce off concrete slab with slight tangential spark scatter + bounce glint
            if (s.Pos.Y <= 0.04f && s.Vel.Y < 0f)
            {
                s.Pos.Y = 0.04f;
                s.Vel.Y = -s.Vel.Y * 0.48f;
                s.Vel.X = s.Vel.X * 0.78f + (NextRand01() - 0.5f) * 3.5f;
                s.Vel.Z = s.Vel.Z * 0.78f + (NextRand01() - 0.5f) * 3.5f;
                s.Intensity = MathF.Min(2.0f, s.Intensity + 0.35f);
            }

            float speed = s.Vel.Length();
            if (speed < 0.08f) continue;

            float lifeNorm = s.Age / s.Life;
            float fade = MathF.Pow(1.0f - lifeNorm, 1.15f);
            float streakLen = Math.Clamp(speed * 0.072f, 0.52f, 2.35f) * (0.60f + 0.40f * fade);
            float width = s.Thickness * (0.70f + 0.30f * fade);

            WriteVelocityStreak(visibleInstances, s.Pos, s.Vel / speed, camForward, streakLen, width, lifeNorm, s.Intensity * fade);
            visibleInstances++;
        }

        // Also render the blazing molten heads of all live arcing cinder projectiles in the same draw call!
        for (int i = 0; i < _cinders.Length && visibleInstances < MaxBallisticSparks; i++)
        {
            if (!_cinders[i].Active) continue;
            ref var c = ref _cinders[i];
            float speed = c.Vel.Length();
            Vector3 dir = speed > 0.1f ? c.Vel / speed : Vector3.Up;
            float lifeNorm = c.Age / c.Life;
            float fade = MathF.Pow(1.0f - lifeNorm, 0.85f);
            float streakLen = Math.Clamp(speed * 0.055f, 0.48f, 1.55f);

            WriteVelocityStreak(visibleInstances, c.Pos, dir, camForward, streakLen, 0.19f * (0.55f + 0.45f * fade), lifeNorm * 0.72f, 1.85f * fade);
            visibleInstances++;
        }

        _activeSparkCount = visibleInstances;
        _sparkMultiMesh.VisibleInstanceCount = visibleInstances;
        _sparkMeshNode.Visible = visibleInstances > 0;

        return volumeTouched;
    }

    public void ClearAll()
    {
        for (int i = 0; i < _domes.Length; i++)
        {
            _domes[i].Active = false;
            if (_domes[i].Node != null) _domes[i].Node.Visible = false;
        }
        for (int i = 0; i < _plasmaCores.Length; i++)
        {
            _plasmaCores[i].Active = false;
            if (_plasmaCores[i].Node != null) _plasmaCores[i].Node.Visible = false;
        }
        for (int i = 0; i < _blastLights.Length; i++)
        {
            _blastLights[i].Active = false;
            if (_blastLights[i].Light != null) _blastLights[i].Light.Visible = false;
        }
        for (int i = 0; i < _sparks.Length; i++)
            _sparks[i].Active = false;
        for (int i = 0; i < _cinders.Length; i++)
            _cinders[i].Active = false;

        _activeSparkCount = 0;
        _activeCinderCount = 0;
        if (_sparkMultiMesh != null) _sparkMultiMesh.VisibleInstanceCount = 0;
        if (_sparkMeshNode != null) _sparkMeshNode.Visible = false;
    }

    private bool HasActiveDomesOrFlashes()
    {
        for (int i = 0; i < _domes.Length; i++)
            if (_domes[i].Active) return true;
        for (int i = 0; i < _plasmaCores.Length; i++)
            if (_plasmaCores[i].Active) return true;
        for (int i = 0; i < _blastLights.Length; i++)
            if (_blastLights[i].Active) return true;
        return false;
    }

    private void SpawnShockwaveDome(Vector3 groundPos, float maxRadius, float strength)
    {
        int idx = _domeCursor;
        _domeCursor = (idx + 1) % _domes.Length;

        ref var d = ref _domes[idx];
        d.Origin = groundPos;
        d.MaxRadius = maxRadius;
        d.ElapsedSec = 0f;
        d.DurationSec = 0.62f;
        d.Strength = strength;
        d.Active = true;

        d.Node.GlobalPosition = groundPos;
        d.Node.Scale = Vector3.One;
        d.Node.SetInstanceShaderParameter("u_progress", 0.01f);
        d.Node.SetInstanceShaderParameter("u_strength", strength);
        d.Node.SetInstanceShaderParameter("u_seed", NextRand01());
        d.Node.Visible = true;
    }

    private void SpawnPlasmaCore(Vector3 pos, float maxRadius)
    {
        int idx = _plasmaCursor;
        _plasmaCursor = (idx + 1) % _plasmaCores.Length;

        ref var p = ref _plasmaCores[idx];
        p.Origin = pos;
        p.MaxRadius = maxRadius;
        p.ElapsedSec = 0f;
        p.DurationSec = 0.34f;
        p.Active = true;

        p.Node.GlobalPosition = pos;
        p.Node.Scale = Vector3.One * 0.7f;
        p.Node.SetInstanceShaderParameter("u_progress", 0.01f);
        p.Node.SetInstanceShaderParameter("u_seed", NextRand01());
        p.Node.Visible = true;
    }

    private void SpawnBlastLight(Vector3 pos, float peakEnergy, float peakRange)
    {
        int idx = _lightCursor;
        _lightCursor = (idx + 1) % _blastLights.Length;

        ref var bl = ref _blastLights[idx];
        bl.Origin = pos;
        bl.PeakEnergy = peakEnergy;
        bl.PeakRange = peakRange;
        bl.ElapsedSec = 0f;
        bl.DurationSec = 0.55f;
        bl.Active = true;

        bl.Light.GlobalPosition = pos;
        bl.Light.LightEnergy = peakEnergy;
        bl.Light.OmniRange = peakRange;
        bl.Light.LightColor = new Color(1.0f, 0.76f, 0.42f);
        bl.Light.Visible = true;
    }

    private void AddSpark(Vector3 pos, Vector3 vel, float life, float thickness, float intensity, bool isCinderHead)
    {
        int idx = _sparkCursor;
        _sparkCursor = (idx + 1) % _sparks.Length;
        _sparks[idx] = new BallisticSpark
        {
            Pos = pos,
            Vel = vel,
            Age = 0f,
            Life = life,
            Thickness = thickness,
            Intensity = intensity,
            IsCinderHead = isCinderHead,
            Active = true
        };
    }

    private void AddCinder(Vector3 pos, Vector3 vel, float life)
    {
        int idx = _cinderCursor;
        _cinderCursor = (idx + 1) % _cinders.Length;
        _cinders[idx] = new FlamingCinder
        {
            Pos = pos,
            Vel = vel,
            Age = 0f,
            Life = life,
            TrailTimer = 0.01f,
            Active = true
        };
    }

    private void WriteVelocityStreak(
        int slot,
        Vector3 pos,
        Vector3 velDir,
        Vector3 camForward,
        float length,
        float width,
        float lifeNorm,
        float intensity)
    {
        Vector3 side = velDir.Cross(camForward);
        if (side.LengthSquared() < 0.0004f)
            side = velDir.Cross(Vector3.Right);
        side = side.Normalized();
        Vector3 normal = side.Cross(velDir).Normalized();

        // QuadMesh lies in XY plane: X = width (side), Y = length (velDir), Z = normal
        var basis = new Basis(side * width, velDir * length, normal);
        _sparkMultiMesh.SetInstanceTransform(slot, new Transform3D(basis, pos - velDir * (length * 0.35f)));
        _sparkMultiMesh.SetInstanceColor(slot, new Color(lifeNorm, Math.Clamp(intensity, 0.1f, 2.5f), 0f, 1f));
    }

    private void BuildShockwavePool()
    {
        var sphere = new SphereMesh
        {
            Radius = 1.0f,
            Height = 2.0f,
            RadialSegments = 36,
            Rings = 18
        };

        Material mat;
        if (ResourceLoader.Exists(ShockwaveShaderPath))
        {
            var shader = GD.Load<Shader>(ShockwaveShaderPath);
            _shockwaveMat = new ShaderMaterial
            {
                Shader = shader,
                RenderPriority = 5 // Pure optical refraction of opaque buildings/floor/shards BEFORE volumetric fireball (6) & sparks (7)
            };
            mat = _shockwaveMat;
        }
        else
        {
            mat = new StandardMaterial3D
            {
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                AlbedoColor = new Color(1.0f, 0.96f, 0.90f, 0.30f)
            };
        }

        var root = new Node3D
        {
            Name = "ShockwaveDomePool",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(root);

        for (int i = 0; i < MaxActiveDomes; i++)
        {
            var mi = new MeshInstance3D
            {
                Name = $"ShockwaveDome_{i}",
                Mesh = sphere,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            root.AddChild(mi);
            _domes[i].Node = mi;
        }
    }

    private void BuildPlasmaCorePool()
    {
        var sphere = new SphereMesh
        {
            Radius = 1.0f,
            Height = 2.0f,
            RadialSegments = 24,
            Rings = 12
        };

        // Procedural HDR incandescent plasma core shader (blinding white-gold -> fiery orange dissolve)
        var plasmaShader = new Shader
        {
            Code = """
shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, unshaded, shadows_disabled;

global uniform float u_sim_time;
instance uniform float u_progress = 0.2;
instance uniform float u_seed = 0.0;

varying vec3 v_local;

float h31(vec3 p) {
    p = fract(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float n3d(vec3 x) {
    vec3 i = floor(x);
    vec3 f = fract(x);
    vec3 u = f * f * (3.0 - 2.0 * f);
    float a = mix(mix(h31(i), h31(i + vec3(1,0,0)), u.x), mix(h31(i + vec3(0,1,0)), h31(i + vec3(1,1,0)), u.x), u.y);
    float b = mix(mix(h31(i + vec3(0,0,1)), h31(i + vec3(1,0,1)), u.x), mix(h31(i + vec3(0,1,1)), h31(i + vec3(1,1,1)), u.x), u.y);
    return mix(a, b, u.z);
}

void vertex() {
    float disp = n3d(VERTEX * 2.8 + vec3(u_seed * 19.0, -u_sim_time * 9.0, u_progress * 4.0)) - 0.45;
    VERTEX += NORMAL * (disp * (0.28 + 0.35 * u_progress));
    v_local = VERTEX;
}

void fragment() {
    float prog = clamp(u_progress, 0.0, 1.0);
    float ndotv = clamp(abs(dot(normalize(NORMAL), normalize(VIEW))), 0.0, 1.0);
    float n = n3d(v_local * 4.5 + vec3(u_seed * 23.0, -u_sim_time * 12.0, 0.0)) * 0.65
            + n3d(v_local * 9.2 - vec3(0.0, u_sim_time * 16.0, u_seed * 11.0)) * 0.35;

    float core_mask = ndotv * 0.85 + n * 0.55 - prog * 1.15;
    float alpha = smoothstep(0.04, 0.48, core_mask) * pow(1.0 - prog, 1.15);
    if (alpha <= 0.01) {
        discard;
    }

    // Blinding HDR plasma core (emission ~14-18) -> fiery orange tongues before vanishing at 0.28s
    float heat = clamp(ndotv * (1.15 - prog * 0.85) + (n - 0.4) * 0.45, 0.0, 1.0);
    vec3 col_edge = vec3(5.8, 0.85, 0.04);
    vec3 col_mid  = vec3(14.5, 6.2, 0.55);
    vec3 col_core = vec3(24.0, 20.5, 11.5);
    vec3 col = heat < 0.5 ? mix(col_edge, col_mid, heat * 2.0) : mix(col_mid, col_core, (heat - 0.5) * 2.0);

    ALBEDO = col;
    ALPHA = clamp(alpha, 0.0, 0.96);
}
"""
        };

        _plasmaMat = new ShaderMaterial
        {
            Shader = plasmaShader,
            RenderPriority = 7
        };

        var root = new Node3D
        {
            Name = "PlasmaCorePool",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(root);

        for (int i = 0; i < MaxActivePlasmaCores; i++)
        {
            var mi = new MeshInstance3D
            {
                Name = $"PlasmaCore_{i}",
                Mesh = sphere,
                MaterialOverride = _plasmaMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            root.AddChild(mi);
            _plasmaCores[i].Node = mi;
        }
    }

    private void BuildBlastLightPool()
    {
        var root = new Node3D
        {
            Name = "BlastFlashLightPool",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(root);

        for (int i = 0; i < MaxActiveBlastLights; i++)
        {
            var light = new OmniLight3D
            {
                Name = $"BlastFlashLight_{i}",
                LightColor = new Color(1.0f, 0.72f, 0.34f),
                LightEnergy = 24.0f,
                OmniRange = 34.0f,
                OmniAttenuation = 1.45f,
                ShadowEnabled = false,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            root.AddChild(light);
            _blastLights[i].Light = light;
        }
    }

    private void BuildBallisticSparkPool()
    {
        var quad = new QuadMesh
        {
            Size = new Vector2(1.0f, 1.0f)
        };

        var sparkShader = new Shader
        {
            Code = """
shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled, unshaded, shadows_disabled;

void fragment() {
    vec2 p = UV * 2.0 - 1.0;
    // Razor-sharp molten needle silhouette: blinding white-gold head, rich glowing orange-red tapered tail
    float across = max(0.0, 1.0 - abs(p.x));
    float along = smoothstep(-1.0, -0.35, p.y) * (1.0 - smoothstep(0.25, 1.0, p.y));
    float core = pow(across, 2.2) * along;
    float halo = pow(across, 0.95) * along;
    if (halo <= 0.02) {
        discard;
    }

    float life_norm = clamp(COLOR.r, 0.0, 1.0);
    float intensity = COLOR.g;

    vec3 halo_col = mix(vec3(5.8, 0.95, 0.02), vec3(2.4, 0.18, 0.01), life_norm);
    vec3 core_col = mix(vec3(18.0, 12.8, 3.8), vec3(7.5, 1.8, 0.08), life_norm);

    ALBEDO = mix(halo_col, core_col, smoothstep(0.18, 0.72, core)) * clamp(intensity, 0.65, 2.2);
    ALPHA = clamp(halo * 0.96, 0.0, 1.0);
}
"""
        };

        var sparkMat = new ShaderMaterial
        {
            Shader = sparkShader,
            RenderPriority = 7
        };

        _sparkMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = false,
            Mesh = quad,
            InstanceCount = MaxBallisticSparks,
            VisibleInstanceCount = 0
        };

        _sparkMeshNode = new MultiMeshInstance3D
        {
            Name = "BallisticSparkStreakPool",
            Multimesh = _sparkMultiMesh,
            MaterialOverride = sparkMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            CustomAabb = new Aabb(new Vector3(-160f, -32f, -160f), new Vector3(320f, 180f, 320f)),
            Visible = false
        };
        AddChild(_sparkMeshNode);
    }

    private Vector3 RandomHemisphereDirection(float minUp, float maxUp)
    {
        float y = minUp + NextRand01() * (maxUp - minUp);
        float theta = NextRand01() * Mathf.Tau;
        float horiz = MathF.Sqrt(MathF.Max(0.001f, 1.0f - y * y));
        return new Vector3(horiz * MathF.Cos(theta), y, horiz * MathF.Sin(theta));
    }

    private uint NextRandU32()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return x;
    }

    private float NextRand01() => (NextRandU32() & 0x00FFFFFFu) / 16777216.0f;
}
