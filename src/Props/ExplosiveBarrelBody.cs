using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Props;

/// <summary>
/// Layer-5 Explosive Barrel RigidBody3D using a beveled polygonal convex hull
/// (NEVER CylinderShape3D). Registers with TimeRewind, monitors heavy impacts and heat,
/// enters a 1.5s sputtering cook-off state with emissive pulse + spark particles,
/// and detonates via SandboxServices.Instance.TriggerBlast.
/// </summary>
public partial class ExplosiveBarrelBody : InteractivePropBody
{
    private bool _isCookingOff;
    private float _cookOffDuration = 1.5f;
    private float _cookOffRemaining;
    private float _cookOffElapsed;
    private float _sputterTickAccum;
    private float _pendingImpactEnergy;
    private Vector3 _pendingImpactPos;
    private Vector3 _pendingImpactNormal;
    private bool _hasPendingImpact;
    private readonly Random _rng = new();

    private CpuParticles3D? _sparkParticles;
    private OmniLight3D? _cookLight;
    private Vector3 _baseVisualLocalPos;

    protected override void BuildColliderAndVisuals()
    {
        // STRICT JOLT RULE: Always beveled convex hull, NEVER CylinderShape3D.
        var shape = PropPhysicsUtil.CreateBeveledCylinderConvexShape(Spec.Radius, Spec.Height, sides: 12, bevel: 0.045f);
        var collider = new CollisionShape3D
        {
            Name = "BarrelConvexCollider",
            Shape = shape
        };
        AddChild(collider);

        Color baseAlbedo = Color.FromHtml(Spec.AlbedoHex);

        if (PropPhysicsUtil.TryLoadGlbCentered(Spec.MeshPath, out Node3D? glbRoot, out List<MeshInstance3D> glbMeshes) && glbRoot != null)
        {
            VisualPivot.AddChild(glbRoot);
            EmissiveMaterials.AddRange(PropPhysicsUtil.CloneMaterialsForEmissivePulse(glbMeshes, baseAlbedo, 0.42f, 0.35f));
        }
        else
        {
            BuildProceduralStudioBarrel(baseAlbedo);
        }

        _baseVisualLocalPos = VisualPivot.Position;
        BuildCookOffVfx();
    }

    private void BuildProceduralStudioBarrel(Color baseAlbedo)
    {
        var drumMat = new StandardMaterial3D
        {
            AlbedoColor = baseAlbedo,
            Roughness = 0.40f,
            Metallic = 0.38f
        };
        EmissiveMaterials.Add(drumMat);

        var bandMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.95f, 0.78f, 0.16f),
            Roughness = 0.48f,
            Metallic = 0.18f
        };
        EmissiveMaterials.Add(bandMat);

        var rimMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.18f, 0.20f, 0.23f),
            Roughness = 0.36f,
            Metallic = 0.72f
        };

        // Main steel drum body
        var bodyMesh = new MeshInstance3D
        {
            Name = "DrumBody",
            Mesh = new CylinderMesh
            {
                TopRadius = Spec.Radius * 0.96f,
                BottomRadius = Spec.Radius * 0.96f,
                Height = Spec.Height * 0.96f,
                RadialSegments = 14,
                Rings = 1
            },
            MaterialOverride = drumMat
        };
        VisualPivot.AddChild(bodyMesh);

        // Two steel rolling ribs + top/bottom chimes
        float[] ribYs = [-Spec.Height * 0.47f, -Spec.Height * 0.18f, Spec.Height * 0.18f, Spec.Height * 0.47f];
        foreach (float ry in ribYs)
        {
            var rib = new MeshInstance3D
            {
                Mesh = new CylinderMesh
                {
                    TopRadius = Spec.Radius,
                    BottomRadius = Spec.Radius,
                    Height = 0.055f,
                    RadialSegments = 14,
                    Rings = 1
                },
                Position = new Vector3(0f, ry, 0f),
                MaterialOverride = rimMat
            };
            VisualPivot.AddChild(rib);
        }

        // High-contrast hazard center stripe
        var stripe = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = Spec.Radius * 0.975f,
                BottomRadius = Spec.Radius * 0.975f,
                Height = Spec.Height * 0.16f,
                RadialSegments = 14,
                Rings = 1
            },
            MaterialOverride = bandMat
        };
        VisualPivot.AddChild(stripe);

        // Top filler bung cap
        var bung = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = 0.055f,
                BottomRadius = 0.055f,
                Height = 0.05f,
                RadialSegments = 8
            },
            Position = new Vector3(Spec.Radius * 0.42f, Spec.Height * 0.49f, 0f),
            MaterialOverride = rimMat
        };
        VisualPivot.AddChild(bung);
    }

    private void BuildCookOffVfx()
    {
        var sparkMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.72f, 0.25f),
            EmissionEnergyMultiplier = 3.5f
        };

        var grad = new Gradient();
        grad.AddPoint(0.0f, new Color(1.0f, 0.96f, 0.75f, 1.0f));
        grad.AddPoint(0.45f, new Color(1.0f, 0.55f, 0.12f, 0.95f));
        grad.AddPoint(1.0f, new Color(0.85f, 0.15f, 0.05f, 0.0f));

        _sparkParticles = new CpuParticles3D
        {
            Name = "CookOffSparks",
            Position = new Vector3(Spec.Radius * 0.35f, Spec.Height * 0.52f, 0f),
            Emitting = false,
            Amount = 32,
            Lifetime = 0.42f,
            Explosiveness = 0.15f,
            Randomness = 0.55f,
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = 0.1f,
            Direction = Vector3.Up,
            Spread = 48f,
            Gravity = new Vector3(0f, -9.8f, 0f),
            InitialVelocityMin = 3.2f,
            InitialVelocityMax = 7.8f,
            ScaleAmountMin = 0.045f,
            ScaleAmountMax = 0.09f,
            ColorRamp = grad,
            Mesh = new BoxMesh
            {
                Size = new Vector3(0.06f, 0.14f, 0.06f),
                Material = sparkMat
            }
        };
        AddChild(_sparkParticles);

        _cookLight = new OmniLight3D
        {
            Name = "CookOffLight",
            Position = new Vector3(0f, Spec.Height * 0.55f, 0f),
            LightColor = new Color(1.0f, 0.55f, 0.18f),
            LightEnergy = 0f,
            OmniRange = 5.5f,
            ShadowEnabled = false,
            Visible = false
        };
        AddChild(_cookLight);
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (IsDetonated || IsParkedInVoid) return;
        if (SandboxServices.Instance?.TimeRewind?.IsRewinding ?? false)
        {
            PrevLinearVelocity = state.LinearVelocity;
            return;
        }

        int contacts = state.GetContactCount();
        float deltaSpeed = (state.LinearVelocity - PrevLinearVelocity).Length();
        float maxEnergy = 0f;
        Vector3 hitPos = GlobalPosition;
        Vector3 hitNormal = Vector3.Up;

        if (contacts > 0)
        {
            for (int i = 0; i < contacts; i++)
            {
                Vector3 impulse = state.GetContactImpulse(i);
                float impSpeed = impulse.Length() / MathF.Max(1.0f, Mass);
                float effSpeed = MathF.Max(impSpeed, deltaSpeed);
                float energy = 0.5f * Mass * effSpeed * effSpeed;
                if (energy > maxEnergy)
                {
                    maxEnergy = energy;
                    hitPos = state.GetContactColliderPosition(i);
                    hitNormal = state.GetContactLocalNormal(i);
                }
            }
        }

        if (maxEnergy > 95f)
        {
            _pendingImpactEnergy = MathF.Max(_pendingImpactEnergy, maxEnergy);
            _pendingImpactPos = hitPos;
            _pendingImpactNormal = hitNormal;
            _hasPendingImpact = true;
        }

        PrevLinearVelocity = state.LinearVelocity;
    }

    protected override void TickPropPhysics(float dt)
    {
        if (IsDetonated) return;

        // Process queued impact energy safely outside _IntegrateForces
        if (_hasPendingImpact)
        {
            float energy = _pendingImpactEnergy;
            Vector3 pos = _pendingImpactPos;
            _hasPendingImpact = false;
            _pendingImpactEnergy = 0f;

            PlayMetalImpactAudio("steel", pos, energy * 0.08f, false);

            // Heavy kinetic impact damages the barrel and triggers cook-off
            if (energy >= 260f)
            {
                float dmg = (energy - 180f) * 0.045f;
                ApplyDamage(dmg, _pendingImpactNormal * 25f, pos);
            }
        }

        if (!_isCookingOff && (CurrentHp <= 0f || AccumulatedHeat >= 1.0f))
        {
            BeginCookOff(Spec.CookOffSec > 0.05f ? Spec.CookOffSec : 1.5f);
        }

        if (_isCookingOff)
        {
            _cookOffElapsed += dt;
            _cookOffRemaining -= dt;
            float progress = Math.Clamp(_cookOffElapsed / MathF.Max(0.1f, _cookOffDuration), 0f, 1f);

            // Accelerating emissive flash pulse: 4 Hz -> 18 Hz
            float freq = Mathf.Lerp(4.0f, 18.0f, progress * progress);
            float pulse = 0.5f + 0.5f * MathF.Sin(_cookOffElapsed * freq * MathF.Tau);
            Color glowCol = new Color(1.0f, Mathf.Lerp(0.32f, 0.92f, progress * pulse), Mathf.Lerp(0.06f, 0.45f, progress * progress));
            float energy = Mathf.Lerp(0.9f, 6.2f, progress) * (0.35f + 0.65f * pulse);
            SetVisualEmissive(glowCol, energy);

            // Subtle sputtering pressure vibration on the visual pivot only (never scaling/jittering RigidBody3D collider)
            float jitterAmp = Mathf.Lerp(0.008f, 0.032f, progress);
            VisualPivot.Position = _baseVisualLocalPos + new Vector3(
                ((float)_rng.NextDouble() * 2f - 1f) * jitterAmp,
                ((float)_rng.NextDouble() * 2f - 1f) * jitterAmp * 0.6f,
                ((float)_rng.NextDouble() * 2f - 1f) * jitterAmp
            );

            if (_cookLight != null)
            {
                _cookLight.Visible = true;
                _cookLight.LightColor = glowCol;
                _cookLight.LightEnergy = Mathf.Lerp(1.2f, 5.5f, progress) * (0.4f + 0.6f * pulse);
            }

            // Periodic sputtering hiss/pop hops
            _sputterTickAccum += dt;
            float sputterInterval = Mathf.Lerp(0.32f, 0.09f, progress);
            if (_sputterTickAccum >= sputterInterval)
            {
                _sputterTickAccum = 0f;
                Sleeping = false;
                ApplyCentralImpulse(new Vector3(
                    ((float)_rng.NextDouble() * 2f - 1f) * 14f,
                    12f + progress * 18f,
                    ((float)_rng.NextDouble() * 2f - 1f) * 14f
                ));
                SandboxServices.Instance?.Audio?.PlayImpact(
                    new ImpactAudioEvent("steel", PropPhysicsUtil.ToSys(GlobalPosition), 14f + progress * 20f, false)
                );
            }

            if (_cookOffRemaining <= 0f)
            {
                Detonate();
            }
        }
        else if (AccumulatedHeat > 0.1f)
        {
            // Subtle warm pre-ignition glow as heat builds up
            float heatNorm = Math.Clamp(AccumulatedHeat, 0f, 1f);
            SetVisualEmissive(new Color(1.0f, 0.35f, 0.08f), heatNorm * 1.1f);
        }
        else
        {
            SetVisualEmissive(Colors.Black, 0f);
        }
    }

    public override void ApplyBlast(BlastEvent blast)
    {
        if (IsDetonated || IsParkedInVoid) return;

        Vector3 origin = PropPhysicsUtil.ToGodot(blast.WorldOrigin);
        float dist = GlobalPosition.DistanceTo(origin);
        base.ApplyBlast(blast);

        if (CurrentHp <= 0f || AccumulatedHeat >= 1.0f)
        {
            // Chain reactions inside blasts cascade rapidly (0.20s - 0.55s) for dramatic domino visuals
            float stagger = Math.Clamp(0.18f + dist * 0.055f, 0.18f, Spec.CookOffSec);
            if (!_isCookingOff)
                BeginCookOff(stagger);
            else
                _cookOffRemaining = MathF.Min(_cookOffRemaining, stagger);
        }
    }

    public override void ApplyDamage(float damage, Vector3 impulse, Vector3 hitPos)
    {
        base.ApplyDamage(damage, impulse, hitPos);
        if (CurrentHp <= 0f && !_isCookingOff && !IsDetonated)
        {
            BeginCookOff(Spec.CookOffSec > 0.05f ? Spec.CookOffSec : 1.5f);
        }
    }

    public override void ApplyHeat(float heatAmount, Vector3 heatSourcePos)
    {
        base.ApplyHeat(heatAmount, heatSourcePos);
        if (AccumulatedHeat >= 1.0f && !_isCookingOff && !IsDetonated)
        {
            BeginCookOff(Spec.CookOffSec > 0.05f ? Spec.CookOffSec : 1.5f);
        }
    }

    public void TriggerCookOff(float? customDurationSec = null)
    {
        if (IsDetonated) return;
        BeginCookOff(customDurationSec ?? (Spec.CookOffSec > 0.05f ? Spec.CookOffSec : 1.5f));
    }

    private void BeginCookOff(float durationSec)
    {
        if (_isCookingOff || IsDetonated) return;
        _isCookingOff = true;
        _cookOffDuration = MathF.Max(0.12f, durationSec);
        _cookOffRemaining = _cookOffDuration;
        _cookOffElapsed = 0f;
        _sputterTickAccum = 0f;
        Sleeping = false;

        if (_sparkParticles != null)
            _sparkParticles.Emitting = true;
        if (_cookLight != null)
            _cookLight.Visible = true;
    }

    private void Detonate()
    {
        if (IsDetonated) return;
        IsDetonated = true;

        Vector3 pos = GlobalPosition;
        var services = SandboxServices.Instance;

        Vector3 basePos = pos - new Vector3(0f, Spec.Height * 0.5f, 0f);
        string payload = FormattableString.Invariant(
            $"{{\"prop\":\"{PropId}\",\"pos\":[{basePos.X:F3},{basePos.Y:F3},{basePos.Z:F3}],\"rot_deg\":{RotationDegrees.Y:F1}}}"
        );
        services?.TimeRewind?.RecordDiscreteEvent(RewindEventKind.PropExploded, PropBodyId, payload);

        OwnerManager?.SpawnBlastFlash(pos, Spec.BlastRadius, new Color(1.0f, 0.62f, 0.20f));

        services?.TriggerBlast(new BlastEvent(
            PropPhysicsUtil.ToSys(pos),
            Spec.BlastRadius,
            Spec.BlastImpulse,
            Spec.StructuralDamage,
            Spec.FireSplashRadius
        ));

        FinalizeDetonationCleanup();
    }
}
