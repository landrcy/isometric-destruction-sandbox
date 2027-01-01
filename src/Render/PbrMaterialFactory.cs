using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Render;

/// <summary>
/// Caches and builds live-tunable Godot 4 2K PBR ShaderMaterials for all architectural
/// materials (including user-cloned F1 custom materials), dual interior fracture faces
/// (concrete/wood/brick interiors), oxidized ribbed rebar, dark-anodized window frames,
/// refractive/reflective architectural glazing, infinite concrete-to-hologram baseplate,
/// and Fresnel build ghost previews.
/// </summary>
public static class PbrMaterialFactory
{
    private const string ArchPbrShaderPath = "res://assets/shaders/arch_pbr_slice.gdshader";
    private const string BaseplateShaderPath = "res://assets/shaders/baseplate_grid.gdshader";
    private const string GhostShaderPath = "res://assets/shaders/ghost_preview.gdshader";
    private const string TextureRoot = "res://assets/textures/pbr";

    private sealed record TextureSet(
        Texture2D Albedo,
        Texture2D Normal,
        Texture2D Roughness,
        Texture2D Ao,
        Texture2D FractureMask,
        Color ReferenceColor,
        float ReferenceRoughness,
        float DefaultTriplanarScale,
        float DefaultParallaxDepth,
        float DefaultMicroDetail
    );

    private static readonly Dictionary<string, ShaderMaterial> MaterialCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, ShaderMaterial> InteriorMaterialCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, ShaderMaterial> RoofShingleCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<StabilityPreviewState, ShaderMaterial> GhostCache = new();

    private static readonly Dictionary<string, TextureSet> TextureCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static Shader? _opaqueArchShader;
    private static Shader? _translucentGlassShader;
    private static Shader? _baseplateShader;
    private static Shader? _hologramFieldShader;
    private static Shader? _ghostShader;

    private static ShaderMaterial? _baseplateMaterial;
    private static ShaderMaterial? _hologramFieldMaterial;
    private static ShaderMaterial? _rebarMaterial;
    private static ShaderMaterial? _frameMetalMaterial;
    private static ShaderMaterial? _asphaltRoadMaterial;
    private static ShaderMaterial? _roofMembraneMaterial;
    private static Texture2D? _blackMaskFallback;
    private static LightingPresetKind _activeMood = LightingPresetKind.DaylightPhotoStudio;

    /// <summary>
    /// Slot 0 (OuterFacade): Returns the shared cached ShaderMaterial for a MaterialSpec.
    /// Supports all 5 core materials plus custom user-created materials from the F1 drawer.
    /// </summary>
    public static ShaderMaterial GetMaterial(MaterialSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        string key = string.IsNullOrWhiteSpace(spec.Id) ? "concrete" : spec.Id;

        if (!MaterialCache.TryGetValue(key, out var mat) || !GodotObject.IsInstanceValid(mat))
        {
            mat = new ShaderMaterial();
            MaterialCache[key] = mat;
        }

        ApplySpecToMaterial(mat, spec, isInterior: false);
        return mat;
    }

    /// <summary>
    /// Convenience overload resolving a material ID via SandboxServices.Instance.Catalog.
    /// </summary>
    public static ShaderMaterial GetMaterial(string materialId)
    {
        var catalog = SandboxServices.Instance?.Catalog;
        MaterialSpec spec = catalog != null
            ? catalog.GetMaterial(materialId)
            : SandboxDataCatalog.CreateDefaults().GetMaterial(materialId);
        return GetMaterial(spec);
    }

    /// <summary>
    /// Slot 1 (FractureInterior): Returns a dedicated high-relief raw fractured interior PBR
    /// ShaderMaterial (crushed concrete aggregate, snapped pale cedar splinters, raw porous
    /// broken terracotta clay, sheared steel, or frosted shattered glass).
    /// </summary>
    public static ShaderMaterial GetInteriorFractureMaterial(MaterialSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        string key = string.IsNullOrWhiteSpace(spec.Id) ? "concrete" : spec.Id;

        if (!InteriorMaterialCache.TryGetValue(key, out var mat) || !GodotObject.IsInstanceValid(mat))
        {
            mat = new ShaderMaterial();
            InteriorMaterialCache[key] = mat;
        }

        ApplySpecToMaterial(mat, spec, isInterior: true);
        return mat;
    }

    /// <summary>
    /// Convenience overload resolving FractureInterior material by ID.
    /// </summary>
    public static ShaderMaterial GetInteriorFractureMaterial(string materialId)
    {
        var catalog = SandboxServices.Instance?.Catalog;
        MaterialSpec spec = catalog != null
            ? catalog.GetMaterial(materialId)
            : SandboxDataCatalog.CreateDefaults().GetMaterial(materialId);
        return GetInteriorFractureMaterial(spec);
    }

    /// <summary>
    /// Slot 2 (Rebar): Returns the shared 2K oxidized ribbed structural steel rebar PBR material
    /// for protruding bent reinforcement bars inside fractured concrete/masonry chunks.
    /// </summary>
    public static ShaderMaterial GetRebarMaterial()
    {
        if (_rebarMaterial != null && GodotObject.IsInstanceValid(_rebarMaterial))
            return _rebarMaterial;

        TextureSet tex = GetTextureSet("rebar");
        _rebarMaterial = new ShaderMaterial
        {
            Shader = LoadOpaqueArchShader()
        };
        BindTextureSet(_rebarMaterial, tex);
        _rebarMaterial.SetShaderParameter("u_albedo_tint", tex.ReferenceColor);
        _rebarMaterial.SetShaderParameter("u_tex_ref_color", tex.ReferenceColor);
        _rebarMaterial.SetShaderParameter("u_roughness_mult", 0.62f);
        _rebarMaterial.SetShaderParameter("u_tex_ref_roughness", tex.ReferenceRoughness);
        _rebarMaterial.SetShaderParameter("u_metallic", 0.64f);
        _rebarMaterial.SetShaderParameter("u_transmission", 0.0f);
        _rebarMaterial.SetShaderParameter("u_normal_strength", 1.45f);
        _rebarMaterial.SetShaderParameter("u_ao_strength", 1.05f);
        _rebarMaterial.SetShaderParameter("u_parallax_depth", 0.018f);
        _rebarMaterial.SetShaderParameter("u_micro_detail_strength", 0.34f);
        _rebarMaterial.SetShaderParameter("u_macro_weathering", 0.25f);
        _rebarMaterial.SetShaderParameter("u_flammable", 0.0f);
        _rebarMaterial.SetShaderParameter("u_triplanar_scale", tex.DefaultTriplanarScale);
        _rebarMaterial.SetShaderParameter("u_triplanar_sharpness", 5.0f);
        return _rebarMaterial;
    }

    /// <summary>
    /// Window mullions, door leaves, handrails, &amp; guardrails (FrameMetal): dark-anodized
    /// architectural aluminum/steel ShaderMaterial.
    /// </summary>
    public static ShaderMaterial GetFrameMetalMaterial()
    {
        if (_frameMetalMaterial != null && GodotObject.IsInstanceValid(_frameMetalMaterial))
            return _frameMetalMaterial;

        TextureSet tex = GetTextureSet("steel");
        Color frameColor = Color.FromHtml("#3C4550");
        _frameMetalMaterial = new ShaderMaterial
        {
            Shader = LoadOpaqueArchShader()
        };
        BindTextureSet(_frameMetalMaterial, tex);
        _frameMetalMaterial.SetShaderParameter("u_albedo_tint", frameColor);
        _frameMetalMaterial.SetShaderParameter("u_tex_ref_color", tex.ReferenceColor);
        _frameMetalMaterial.SetShaderParameter("u_roughness_mult", 0.34f);
        _frameMetalMaterial.SetShaderParameter("u_tex_ref_roughness", tex.ReferenceRoughness);
        _frameMetalMaterial.SetShaderParameter("u_metallic", 0.76f);
        _frameMetalMaterial.SetShaderParameter("u_transmission", 0.0f);
        _frameMetalMaterial.SetShaderParameter("u_normal_strength", 0.45f);
        _frameMetalMaterial.SetShaderParameter("u_ao_strength", 0.85f);
        _frameMetalMaterial.SetShaderParameter("u_parallax_depth", 0.005f);
        _frameMetalMaterial.SetShaderParameter("u_micro_detail_strength", 0.12f);
        _frameMetalMaterial.SetShaderParameter("u_macro_weathering", 0.18f);
        _frameMetalMaterial.SetShaderParameter("u_flammable", 0.0f);
        _frameMetalMaterial.SetShaderParameter("u_triplanar_scale", 0.85f);
        _frameMetalMaterial.SetShaderParameter("u_triplanar_sharpness", 6.0f);
        return _frameMetalMaterial;
    }

    /// <summary>
    /// Highway bridge roadway deck (AsphaltRoad): 2K weathered dark highway aggregate asphalt
    /// with tire track wear, sealed micro-cracks, and fine stone grit.
    /// </summary>
    public static ShaderMaterial GetAsphaltRoadMaterial()
    {
        if (_asphaltRoadMaterial != null && GodotObject.IsInstanceValid(_asphaltRoadMaterial))
            return _asphaltRoadMaterial;

        TextureSet tex = GetTextureSet("asphalt");
        _asphaltRoadMaterial = new ShaderMaterial
        {
            Shader = LoadOpaqueArchShader()
        };
        BindTextureSet(_asphaltRoadMaterial, tex);
        _asphaltRoadMaterial.SetShaderParameter("u_albedo_tint", tex.ReferenceColor);
        _asphaltRoadMaterial.SetShaderParameter("u_tex_ref_color", tex.ReferenceColor);
        _asphaltRoadMaterial.SetShaderParameter("u_roughness_mult", 0.82f);
        _asphaltRoadMaterial.SetShaderParameter("u_tex_ref_roughness", tex.ReferenceRoughness);
        _asphaltRoadMaterial.SetShaderParameter("u_metallic", 0.02f);
        _asphaltRoadMaterial.SetShaderParameter("u_transmission", 0.0f);
        _asphaltRoadMaterial.SetShaderParameter("u_normal_strength", 1.15f);
        _asphaltRoadMaterial.SetShaderParameter("u_ao_strength", 1.15f);
        _asphaltRoadMaterial.SetShaderParameter("u_parallax_depth", tex.DefaultParallaxDepth);
        _asphaltRoadMaterial.SetShaderParameter("u_micro_detail_strength", tex.DefaultMicroDetail);
        _asphaltRoadMaterial.SetShaderParameter("u_macro_weathering", 0.52f);
        _asphaltRoadMaterial.SetShaderParameter("u_flammable", 0.0f);
        _asphaltRoadMaterial.SetShaderParameter("u_force_local_triplanar", 1.0f);
        _asphaltRoadMaterial.SetShaderParameter("u_triplanar_scale", 0.50f);
        _asphaltRoadMaterial.SetShaderParameter("u_triplanar_sharpness", 6.0f);
        return _asphaltRoadMaterial;
    }

    /// <summary>
    /// Pitched architectural roof covering (RoofShingle): 2K overlapping weathered dark
    /// charcoal-slate roof shingles (#363B42) for wood/brick houses, or dark weathered
    /// standing-seam architectural zinc (#424954) for steel/concrete roofs.
    /// </summary>
    public static ShaderMaterial GetRoofShingleMaterial(MaterialSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        string baseFamily = ResolveBaseTextureFamily(spec);
        bool metalRoof = baseFamily == "steel" || baseFamily == "concrete"
            || spec.FractureStyle == FractureArchetype.MetalBend;
        string cacheKey = metalRoof ? "zinc_roof" : (spec.Flammability > 0.15f ? "slate_shingle_wood" : "slate_shingle_masonry");

        if (RoofShingleCache.TryGetValue(cacheKey, out var existing) && GodotObject.IsInstanceValid(existing))
            return existing;

        TextureSet tex = GetTextureSet("roof_shingle");
        var mat = new ShaderMaterial
        {
            Shader = LoadOpaqueArchShader()
        };
        BindTextureSet(mat, tex);

        if (metalRoof)
        {
            mat.SetShaderParameter("u_albedo_tint", Color.FromHtml("#444C57"));
            mat.SetShaderParameter("u_roughness_mult", 0.48f);
            mat.SetShaderParameter("u_metallic", 0.56f);
            mat.SetShaderParameter("u_normal_strength", 0.96f);
            mat.SetShaderParameter("u_ao_strength", 1.12f);
            mat.SetShaderParameter("u_flammable", 0.0f);
        }
        else
        {
            mat.SetShaderParameter("u_albedo_tint", Color.FromHtml("#363B42"));
            mat.SetShaderParameter("u_roughness_mult", 0.87f);
            mat.SetShaderParameter("u_metallic", 0.04f);
            mat.SetShaderParameter("u_normal_strength", 1.28f);
            mat.SetShaderParameter("u_ao_strength", 1.28f);
            mat.SetShaderParameter("u_flammable", spec.Flammability > 0.15f ? 1.0f : 0.0f);
        }

        mat.SetShaderParameter("u_tex_ref_color", tex.ReferenceColor);
        mat.SetShaderParameter("u_tex_ref_roughness", tex.ReferenceRoughness);
        mat.SetShaderParameter("u_transmission", 0.0f);
        mat.SetShaderParameter("u_parallax_depth", tex.DefaultParallaxDepth);
        mat.SetShaderParameter("u_micro_detail_strength", tex.DefaultMicroDetail);
        mat.SetShaderParameter("u_macro_weathering", 0.52f);
        mat.SetShaderParameter("u_force_local_triplanar", 1.0f);
        mat.SetShaderParameter("u_triplanar_scale", 0.50f);
        mat.SetShaderParameter("u_triplanar_sharpness", 6.0f);

        RoofShingleCache[cacheKey] = mat;
        return mat;
    }

    /// <summary>
    /// Convenience overload resolving RoofShingle material by parent material ID.
    /// </summary>
    public static ShaderMaterial GetRoofShingleMaterial(string materialId)
    {
        var catalog = SandboxServices.Instance?.Catalog;
        MaterialSpec spec = catalog != null
            ? catalog.GetMaterial(materialId)
            : SandboxDataCatalog.CreateDefaults().GetMaterial(materialId);
        return GetRoofShingleMaterial(spec);
    }

    /// <summary>
    /// Commercial flat roof surface (RoofMembrane): 2K matte weathered dark ballast gravel &amp;
    /// rolled EPDM membrane (#454A52) so skyscraper &amp; factory roofs never reflect like blue pools.
    /// </summary>
    public static ShaderMaterial GetRoofMembraneMaterial()
    {
        if (_roofMembraneMaterial != null && GodotObject.IsInstanceValid(_roofMembraneMaterial))
            return _roofMembraneMaterial;

        TextureSet tex = GetTextureSet("roof_membrane");
        _roofMembraneMaterial = new ShaderMaterial
        {
            Shader = LoadOpaqueArchShader()
        };
        BindTextureSet(_roofMembraneMaterial, tex);
        _roofMembraneMaterial.SetShaderParameter("u_albedo_tint", tex.ReferenceColor);
        _roofMembraneMaterial.SetShaderParameter("u_tex_ref_color", tex.ReferenceColor);
        _roofMembraneMaterial.SetShaderParameter("u_roughness_mult", 0.90f);
        _roofMembraneMaterial.SetShaderParameter("u_tex_ref_roughness", tex.ReferenceRoughness);
        _roofMembraneMaterial.SetShaderParameter("u_metallic", 0.02f);
        _roofMembraneMaterial.SetShaderParameter("u_transmission", 0.0f);
        _roofMembraneMaterial.SetShaderParameter("u_normal_strength", 1.15f);
        _roofMembraneMaterial.SetShaderParameter("u_ao_strength", 1.18f);
        _roofMembraneMaterial.SetShaderParameter("u_parallax_depth", tex.DefaultParallaxDepth);
        _roofMembraneMaterial.SetShaderParameter("u_micro_detail_strength", tex.DefaultMicroDetail);
        _roofMembraneMaterial.SetShaderParameter("u_macro_weathering", 0.62f);
        _roofMembraneMaterial.SetShaderParameter("u_flammable", 0.0f);
        _roofMembraneMaterial.SetShaderParameter("u_force_local_triplanar", 0.0f);
        _roofMembraneMaterial.SetShaderParameter("u_triplanar_scale", tex.DefaultTriplanarScale);
        _roofMembraneMaterial.SetShaderParameter("u_triplanar_sharpness", 6.0f);
        return _roofMembraneMaterial;
    }

    /// <summary>
    /// Returns the refractive &amp; Fresnel-reflective architectural glazing material for Window/Curtain Wall panes.
    /// </summary>
    public static ShaderMaterial GetGlassPaneMaterial() => GetMaterial("glass");

    /// <summary>
    /// Returns the cached Fresnel hologram ShaderMaterial for Build &amp; Blueprint ghost previews.
    /// </summary>
    public static ShaderMaterial GetGhostMaterial(StabilityPreviewState state)
    {
        if (GhostCache.TryGetValue(state, out var existing) && GodotObject.IsInstanceValid(existing))
            return existing;

        var mat = new ShaderMaterial
        {
            Shader = LoadGhostShader()
        };

        switch (state)
        {
            case StabilityPreviewState.Stable:
                mat.SetShaderParameter("u_tint_color", new Color(0.14f, 0.79f, 0.96f, 1.0f));
                mat.SetShaderParameter("u_fresnel_power", 2.2f);
                mat.SetShaderParameter("u_alpha", 0.30f);
                mat.SetShaderParameter("u_scanline_density", 13.0f);
                mat.SetShaderParameter("u_scanline_speed", 1.8f);
                mat.SetShaderParameter("u_pulse_speed", 2.0f);
                mat.SetShaderParameter("u_edge_boost", 1.85f);
                break;

            case StabilityPreviewState.NearLimit:
                mat.SetShaderParameter("u_tint_color", new Color(0.98f, 0.66f, 0.14f, 1.0f));
                mat.SetShaderParameter("u_fresnel_power", 2.0f);
                mat.SetShaderParameter("u_alpha", 0.36f);
                mat.SetShaderParameter("u_scanline_density", 16.0f);
                mat.SetShaderParameter("u_scanline_speed", 2.8f);
                mat.SetShaderParameter("u_pulse_speed", 4.2f);
                mat.SetShaderParameter("u_edge_boost", 2.05f);
                break;

            case StabilityPreviewState.WillCollapse:
                mat.SetShaderParameter("u_tint_color", new Color(0.96f, 0.20f, 0.18f, 1.0f));
                mat.SetShaderParameter("u_fresnel_power", 1.8f);
                mat.SetShaderParameter("u_alpha", 0.42f);
                mat.SetShaderParameter("u_scanline_density", 20.0f);
                mat.SetShaderParameter("u_scanline_speed", 4.2f);
                mat.SetShaderParameter("u_pulse_speed", 7.5f);
                mat.SetShaderParameter("u_edge_boost", 2.35f);
                break;

            case StabilityPreviewState.Blocked:
            default:
                mat.SetShaderParameter("u_tint_color", new Color(0.72f, 0.22f, 0.28f, 1.0f));
                mat.SetShaderParameter("u_fresnel_power", 2.4f);
                mat.SetShaderParameter("u_alpha", 0.34f);
                mat.SetShaderParameter("u_scanline_density", 26.0f);
                mat.SetShaderParameter("u_scanline_speed", 0.8f);
                mat.SetShaderParameter("u_pulse_speed", 3.0f);
                mat.SetShaderParameter("u_edge_boost", 1.45f);
                break;
        }

        GhostCache[state] = mat;
        return mat;
    }

    /// <summary>
    /// Returns the opaque alpha-scissored solid concrete core + cyan dissolve frontier ShaderMaterial.
    /// </summary>
    public static ShaderMaterial GetBaseplateMaterial(float halfSizeMeters = 32.0f)
    {
        if (_baseplateMaterial == null || !GodotObject.IsInstanceValid(_baseplateMaterial))
        {
            TextureSet tex = GetTextureSet("baseplate");
            _baseplateMaterial = new ShaderMaterial
            {
                Shader = LoadBaseplateShader()
            };
            BindTextureSet(_baseplateMaterial, tex);
            _baseplateMaterial.SetShaderParameter("u_grid_size", 2.0f);
            _baseplateMaterial.SetShaderParameter("u_tex_scale", 0.125f);
            _baseplateMaterial.SetShaderParameter("u_normal_strength", 0.78f);
            ApplyBaseplateLightingMood(_activeMood);
        }

        _baseplateMaterial.SetShaderParameter("u_half_size", halfSizeMeters);
        return _baseplateMaterial;
    }

    /// <summary>
    /// Returns the infinite 520m x 520m translucent cyan holographic coordinate grid ShaderMaterial
    /// extending endlessly from the concrete dissolve frontier into horizon depth fog.
    /// </summary>
    public static ShaderMaterial GetHologramFieldMaterial(float halfSizeMeters = 32.0f)
    {
        if (_hologramFieldMaterial == null || !GodotObject.IsInstanceValid(_hologramFieldMaterial))
        {
            _hologramFieldMaterial = new ShaderMaterial
            {
                Shader = GetInfiniteHologramFieldShader()
            };
            _hologramFieldMaterial.SetShaderParameter("u_grid_size", 2.0f);
            ApplyBaseplateLightingMood(_activeMood);
        }

        _hologramFieldMaterial.SetShaderParameter("u_half_size", halfSizeMeters);
        return _hologramFieldMaterial;
    }

    /// <summary>
    /// Adapts the concrete core deck, infinite hologram grid, and architectural glass sky reflections
    /// to the active cinema LightingPresetKind.
    /// </summary>
    public static void ApplyBaseplateLightingMood(LightingPresetKind preset)
    {
        _activeMood = preset;

        if (_baseplateMaterial != null && GodotObject.IsInstanceValid(_baseplateMaterial))
        {
            switch (preset)
            {
                case LightingPresetKind.GoldenHourCinematic:
                    _baseplateMaterial.SetShaderParameter("u_deck_tint", new Color(0.75f, 0.71f, 0.66f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_major_grid_color", new Color(0.54f, 0.50f, 0.47f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_macro_grid_color", new Color(0.41f, 0.38f, 0.36f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_minor_tick_color", new Color(0.58f, 0.54f, 0.51f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_holo_color", new Color(0.16f, 0.88f, 1.0f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_holo_emission_gain", 2.9f);
                    _baseplateMaterial.SetShaderParameter("u_core_grid_glow", 0.0f);
                    _baseplateMaterial.SetShaderParameter("u_core_grid_opacity", 0.32f);
                    break;

                case LightingPresetKind.DarkHolodeck:
                    // Sleek dark matte obsidian architectural concrete in solid core — ZERO loud plaid grid
                    _baseplateMaterial.SetShaderParameter("u_deck_tint", new Color(0.088f, 0.106f, 0.142f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_major_grid_color", new Color(0.12f, 0.21f, 0.28f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_macro_grid_color", new Color(0.16f, 0.31f, 0.42f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_minor_tick_color", new Color(0.12f, 0.20f, 0.26f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_holo_color", new Color(0.16f, 0.89f, 1.0f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_holo_emission_gain", 4.6f);
                    _baseplateMaterial.SetShaderParameter("u_core_grid_glow", 0.11f);
                    _baseplateMaterial.SetShaderParameter("u_core_grid_opacity", 0.42f);
                    break;

                case LightingPresetKind.DaylightPhotoStudio:
                default:
                    _baseplateMaterial.SetShaderParameter("u_deck_tint", new Color(0.73f, 0.77f, 0.81f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_major_grid_color", new Color(0.54f, 0.58f, 0.63f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_macro_grid_color", new Color(0.42f, 0.47f, 0.53f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_minor_tick_color", new Color(0.58f, 0.62f, 0.67f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_holo_color", new Color(0.14f, 0.85f, 1.0f, 1.0f));
                    _baseplateMaterial.SetShaderParameter("u_holo_emission_gain", 2.45f);
                    _baseplateMaterial.SetShaderParameter("u_core_grid_glow", 0.0f);
                    _baseplateMaterial.SetShaderParameter("u_core_grid_opacity", 0.34f);
                    break;
            }
        }

        if (_hologramFieldMaterial != null && GodotObject.IsInstanceValid(_hologramFieldMaterial))
        {
            switch (preset)
            {
                case LightingPresetKind.GoldenHourCinematic:
                    _hologramFieldMaterial.SetShaderParameter("u_substrate_color", new Color(0.10f, 0.16f, 0.23f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_holo_color", new Color(0.15f, 0.86f, 1.0f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_accent_color", new Color(0.52f, 0.96f, 1.0f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_fog_color", new Color(0.88f, 0.64f, 0.45f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_glow_strength", 1.95f);
                    _hologramFieldMaterial.SetShaderParameter("u_substrate_alpha", 0.36f);
                    _hologramFieldMaterial.SetShaderParameter("u_line_alpha", 0.84f);
                    break;

                case LightingPresetKind.DarkHolodeck:
                    // Sleek Tron Legacy / Blade Runner 2049 midnight holodeck minimalism
                    _hologramFieldMaterial.SetShaderParameter("u_substrate_color", new Color(0.015f, 0.042f, 0.082f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_holo_color", new Color(0.12f, 0.84f, 1.0f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_accent_color", new Color(0.55f, 0.96f, 1.0f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_fog_color", new Color(0.05f, 0.10f, 0.16f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_glow_strength", 2.65f);
                    _hologramFieldMaterial.SetShaderParameter("u_substrate_alpha", 0.74f);
                    _hologramFieldMaterial.SetShaderParameter("u_line_alpha", 0.90f);
                    break;

                case LightingPresetKind.DaylightPhotoStudio:
                default:
                    _hologramFieldMaterial.SetShaderParameter("u_substrate_color", new Color(0.14f, 0.30f, 0.42f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_holo_color", new Color(0.06f, 0.72f, 0.94f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_accent_color", new Color(0.32f, 0.92f, 1.0f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_fog_color", new Color(0.80f, 0.86f, 0.92f, 1.0f));
                    _hologramFieldMaterial.SetShaderParameter("u_glow_strength", 1.65f);
                    _hologramFieldMaterial.SetShaderParameter("u_substrate_alpha", 0.22f);
                    _hologramFieldMaterial.SetShaderParameter("u_line_alpha", 0.78f);
                    break;
            }
        }

        // Sync realistic skybox reflection palette across all cached architectural glass materials
        foreach (var mat in MaterialCache.Values)
        {
            if (GodotObject.IsInstanceValid(mat) && mat.Shader == _translucentGlassShader)
            {
                ApplyGlassSkyMood(mat, preset);
            }
        }
    }

    private static void ApplyGlassSkyMood(ShaderMaterial mat, LightingPresetKind preset)
    {
        switch (preset)
        {
            case LightingPresetKind.GoldenHourCinematic:
                mat.SetShaderParameter("u_sky_refl_top", new Color(0.18f, 0.34f, 0.56f, 1.0f));
                mat.SetShaderParameter("u_sky_refl_horizon", new Color(0.94f, 0.64f, 0.38f, 1.0f));
                mat.SetShaderParameter("u_sky_refl_strength", 0.96f);
                break;

            case LightingPresetKind.DarkHolodeck:
                mat.SetShaderParameter("u_sky_refl_top", new Color(0.04f, 0.13f, 0.24f, 1.0f));
                mat.SetShaderParameter("u_sky_refl_horizon", new Color(0.14f, 0.68f, 0.88f, 1.0f));
                mat.SetShaderParameter("u_sky_refl_strength", 0.92f);
                break;

            case LightingPresetKind.DaylightPhotoStudio:
            default:
                mat.SetShaderParameter("u_sky_refl_top", new Color(0.22f, 0.44f, 0.70f, 1.0f));
                mat.SetShaderParameter("u_sky_refl_horizon", new Color(0.72f, 0.82f, 0.90f, 1.0f));
                mat.SetShaderParameter("u_sky_refl_strength", 0.92f);
                break;
        }
    }

    /// <summary>
    /// Refreshes every cached exterior and interior fracture ShaderMaterial in place from the live
    /// SandboxDataCatalog so editing sliders in the F1 drawer updates standing &amp; shattered pieces live.
    /// </summary>
    public static void RefreshAll(SandboxDataCatalog catalog)
    {
        if (catalog == null) return;

        foreach (var spec in catalog.Materials.Values)
        {
            if (MaterialCache.TryGetValue(spec.Id, out var cached) && GodotObject.IsInstanceValid(cached))
            {
                ApplySpecToMaterial(cached, spec, isInterior: false);
            }
            else
            {
                GetMaterial(spec);
            }

            if (InteriorMaterialCache.TryGetValue(spec.Id, out var cachedInt) && GodotObject.IsInstanceValid(cachedInt))
            {
                ApplySpecToMaterial(cachedInt, spec, isInterior: true);
            }
        }
    }

    /// <summary>
    /// Clears cached ShaderMaterials and textures cleanly (e.g. scene teardown).
    /// </summary>
    public static void ClearCache()
    {
        MaterialCache.Clear();
        InteriorMaterialCache.Clear();
        RoofShingleCache.Clear();
        GhostCache.Clear();
        TextureCache.Clear();
        _baseplateMaterial = null;
        _hologramFieldMaterial = null;
        _rebarMaterial = null;
        _frameMetalMaterial = null;
        _asphaltRoadMaterial = null;
        _roofMembraneMaterial = null;
        _blackMaskFallback = null;
        _opaqueArchShader = null;
        _translucentGlassShader = null;
        _baseplateShader = null;
        _hologramFieldShader = null;
        _ghostShader = null;
    }

    private static void ApplySpecToMaterial(ShaderMaterial mat, MaterialSpec spec, bool isInterior)
    {
        bool isTranslucent = spec.Transmission > 0.05f;
        Shader targetShader = isTranslucent ? GetTranslucentGlassShader() : LoadOpaqueArchShader();
        if (mat.Shader != targetShader)
        {
            mat.Shader = targetShader;
        }

        string baseFamily = ResolveBaseTextureFamily(spec);
        string textureKey = isInterior ? ResolveInteriorTextureKey(baseFamily) : baseFamily;
        TextureSet tex = GetTextureSet(textureKey);

        // Preserve exact custom color overrides from Material & Stress Studio while keeping
        // realistic raw interior hues (e.g., paler snapped wood, dusty crushed concrete, bright sheared steel)
        Color baseRef = GetBaseFamilyReferenceColor(baseFamily);
        Color specColor = ParseHexSafe(spec.AlbedoHex, baseRef);
        Color tint;
        if (isInterior)
        {
            if (baseFamily == "steel")
            {
                // Freshly sheared bright metallic interior steel
                tint = specColor.Lightened(0.28f);
            }
            else
            {
                // Shift interior tint relative to any user ColorPicker edit on the parent material
                float editDist = Mathf.Sqrt(
                    Mathf.Pow(specColor.R - baseRef.R, 2f)
                    + Mathf.Pow(specColor.G - baseRef.G, 2f)
                    + Mathf.Pow(specColor.B - baseRef.B, 2f)
                );
                tint = editDist > 0.04f ? specColor.Lerp(tex.ReferenceColor, 0.25f) : tex.ReferenceColor;
                if (baseFamily == "concrete")
                {
                    tint = tint.Lightened(0.16f);
                }
            }
        }
        else
        {
            tint = specColor;
        }

        BindTextureSet(mat, tex);

        mat.SetShaderParameter("u_albedo_tint", tint);
        mat.SetShaderParameter("u_tex_ref_color", tex.ReferenceColor);

        float targetRough = isInterior
            ? (baseFamily == "steel" ? Mathf.Clamp(spec.Roughness * 0.78f, 0.16f, 0.45f)
               : baseFamily == "glass" ? Mathf.Clamp(spec.Roughness + 0.18f, 0.18f, 0.45f)
               : Mathf.Clamp(Mathf.Max(spec.Roughness, 0.88f), 0.75f, 0.99f))
            : Mathf.Clamp(spec.Roughness, 0.02f, 1.0f);

        float targetMetal = isInterior && baseFamily == "steel"
            ? Mathf.Clamp(Mathf.Max(spec.Metallic, 0.92f), 0.0f, 1.0f)
            : Mathf.Clamp(spec.Metallic, 0.0f, 1.0f);

        float targetNormal = isInterior
            ? Mathf.Clamp(Mathf.Max(spec.NormalStrength * 1.45f, 1.15f), 0.2f, 2.4f)
            : (baseFamily == "concrete"
                ? Mathf.Clamp(Mathf.Max(spec.NormalStrength * 1.25f, 0.95f), 0.0f, 2.2f)
                : Mathf.Clamp(spec.NormalStrength, 0.0f, 2.2f));

        mat.SetShaderParameter("u_roughness_mult", targetRough);
        mat.SetShaderParameter("u_tex_ref_roughness", tex.ReferenceRoughness);
        mat.SetShaderParameter("u_metallic", targetMetal);
        mat.SetShaderParameter("u_transmission", Mathf.Clamp(spec.Transmission, 0.0f, 1.0f));
        mat.SetShaderParameter("u_normal_strength", targetNormal);
        mat.SetShaderParameter("u_triplanar_scale", tex.DefaultTriplanarScale);
        mat.SetShaderParameter("u_triplanar_sharpness", isInterior ? 4.5f : 6.0f);

        if (!isTranslucent)
        {
            float aoStr = isInterior ? (baseFamily == "concrete" ? 0.96f : 1.18f)
                : (baseFamily == "concrete" ? 1.12f
                : baseFamily == "brick" ? 1.05f : 0.92f);
            float weatherStr = isInterior ? 0.22f
                : (baseFamily == "concrete" ? 0.70f
                : baseFamily == "brick" ? 0.65f
                : baseFamily == "steel" ? 0.35f : 0.55f);
            mat.SetShaderParameter("u_ao_strength", aoStr);
            mat.SetShaderParameter("u_parallax_depth", tex.DefaultParallaxDepth);
            mat.SetShaderParameter("u_micro_detail_strength", tex.DefaultMicroDetail);
            mat.SetShaderParameter("u_macro_weathering", weatherStr);
            mat.SetShaderParameter("u_flammable", spec.Flammability > 0.15f ? 1.0f : 0.0f);
        }
        else
        {
            ApplyGlassSkyMood(mat, _activeMood);
        }
    }

    private static void BindTextureSet(ShaderMaterial mat, TextureSet tex)
    {
        mat.SetShaderParameter("u_albedo_tex", tex.Albedo);
        mat.SetShaderParameter("u_normal_tex", tex.Normal);
        mat.SetShaderParameter("u_roughness_tex", tex.Roughness);
        mat.SetShaderParameter("u_ao_tex", tex.Ao);
        mat.SetShaderParameter("u_fracture_mask_tex", tex.FractureMask);
    }

    private static Texture2D GetBlackMaskFallback()
    {
        if (_blackMaskFallback != null && GodotObject.IsInstanceValid(_blackMaskFallback))
            return _blackMaskFallback;

        var img = Image.CreateEmpty(4, 4, false, Image.Format.L8);
        img.Fill(Colors.Black);
        _blackMaskFallback = ImageTexture.CreateFromImage(img);
        return _blackMaskFallback;
    }

    private static string ResolveBaseTextureFamily(MaterialSpec spec)
    {
        if (IsKnownBaseFamily(spec.Id)) return spec.Id.ToLowerInvariant();
        if (IsKnownBaseFamily(spec.AudioBankId)) return spec.AudioBankId.ToLowerInvariant();

        return spec.FractureStyle switch
        {
            FractureArchetype.Splinter => "wood",
            FractureArchetype.Masonry => "brick",
            FractureArchetype.Slab => "concrete",
            FractureArchetype.MetalBend => "steel",
            FractureArchetype.GlassShatter => "glass",
            _ => "concrete"
        };
    }

    private static string ResolveInteriorTextureKey(string baseFamily) => baseFamily switch
    {
        "concrete" => "concrete_interior",
        "wood" => "wood_interior",
        "brick" => "brick_interior",
        "steel" => "steel",
        "glass" => "glass",
        _ => "concrete_interior"
    };

    private static Color GetBaseFamilyReferenceColor(string baseFamily) => baseFamily switch
    {
        "wood" => Color.FromHtml("#8C6D50"),
        "brick" => Color.FromHtml("#86473B"),
        "concrete" => Color.FromHtml("#95989C"),
        "steel" => Color.FromHtml("#343B44"),
        "glass" => Color.FromHtml("#98C6D6"),
        _ => Color.FromHtml("#95989C")
    };

    private static bool IsKnownBaseFamily(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        return id.Equals("wood", StringComparison.OrdinalIgnoreCase)
            || id.Equals("brick", StringComparison.OrdinalIgnoreCase)
            || id.Equals("concrete", StringComparison.OrdinalIgnoreCase)
            || id.Equals("steel", StringComparison.OrdinalIgnoreCase)
            || id.Equals("glass", StringComparison.OrdinalIgnoreCase);
    }

    private static TextureSet GetTextureSet(string family)
    {
        string key = family.ToLowerInvariant();
        if (TextureCache.TryGetValue(key, out var cached)
            && GodotObject.IsInstanceValid(cached.Albedo)
            && GodotObject.IsInstanceValid(cached.Normal)
            && GodotObject.IsInstanceValid(cached.Roughness)
            && GodotObject.IsInstanceValid(cached.Ao)
            && GodotObject.IsInstanceValid(cached.FractureMask))
        {
            return cached;
        }

        // Wave 8 photographic 2K PBR suite: core 5 architectural materials LOCKED to triplanar scale 0.50
        // so 1 texture tile = exact 2.00m grid piece matching *_fracture_mask.png & texture_fracture_patterns.json!
        (Color refColor, float refRough, float triScale, float parallax, float micro, bool hasFractureMask) = key switch
        {
            "wood"              => (Color.FromHtml("#8C6D50"), 0.78f, 0.50f, 0.012f, 0.16f, true),
            "brick"             => (Color.FromHtml("#86473B"), 0.86f, 0.50f, 0.016f, 0.20f, true),
            "concrete"          => (Color.FromHtml("#95989C"), 0.84f, 0.50f, 0.012f, 0.18f, true),
            "steel"             => (Color.FromHtml("#343B44"), 0.39f, 0.50f, 0.008f, 0.10f, true),
            "glass"             => (Color.FromHtml("#98C6D6"), 0.09f, 0.50f, 0.000f, 0.00f, true),
            "baseplate"         => (Color.FromHtml("#CDD3DA"), 0.67f, 0.125f, 0.000f, 0.00f, false),
            "asphalt"           => (Color.FromHtml("#3D4044"), 0.85f, 0.50f, 0.014f, 0.24f, false),
            "roof_shingle"      => (Color.FromHtml("#363B42"), 0.79f, 0.50f, 0.016f, 0.22f, false),
            "roof_membrane"     => (Color.FromHtml("#454A52"), 0.88f, 0.45f, 0.014f, 0.24f, false),
            "concrete_interior" => (Color.FromHtml("#999B9E"), 0.91f, 0.65f, 0.022f, 0.34f, false),
            "wood_interior"     => (Color.FromHtml("#CEAA7A"), 0.90f, 0.60f, 0.018f, 0.30f, false),
            "brick_interior"    => (Color.FromHtml("#9B4E39"), 0.92f, 0.65f, 0.020f, 0.32f, false),
            "rebar"             => (Color.FromHtml("#58463B"), 0.52f, 2.80f, 0.018f, 0.32f, false),
            _                   => (Color.FromHtml("#95989C"), 0.84f, 0.50f, 0.012f, 0.18f, false)
        };

        Texture2D albedo = LoadTextureSafe($"{TextureRoot}/{key}_albedo.png", refColor, isNormal: false);
        Texture2D normal = LoadTextureSafe($"{TextureRoot}/{key}_normal.png", new Color(0.5f, 0.5f, 1.0f), isNormal: true);
        Texture2D roughness = LoadTextureSafe($"{TextureRoot}/{key}_roughness.png", new Color(refRough, refRough, refRough), isNormal: false);
        Texture2D ao = LoadTextureSafe($"{TextureRoot}/{key}_ao.png", Colors.White, isNormal: false);
        Texture2D fractureMask = hasFractureMask
            ? LoadTextureSafe($"{TextureRoot}/{key}_fracture_mask.png", Colors.Black, isNormal: false)
            : GetBlackMaskFallback();

        var set = new TextureSet(albedo, normal, roughness, ao, fractureMask, refColor, refRough, triScale, parallax, micro);
        TextureCache[key] = set;
        return set;
    }

    private static Texture2D LoadTextureSafe(string resPath, Color fallbackColor, bool isNormal)
    {
        try
        {
            if (ResourceLoader.Exists(resPath))
            {
                var loaded = ResourceLoader.Load<Texture2D>(resPath);
                if (loaded != null) return loaded;
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[PbrMaterialFactory] ResourceLoader fallback for {resPath}: {ex.Message}");
        }

        // Direct PNG disk load fallback (ensures 2K PBR maps load cleanly even before editor import scan)
        try
        {
            string globalPath = ProjectSettings.GlobalizePath(resPath);
            if (System.IO.File.Exists(globalPath))
            {
                var img = new Image();
                if (img.Load(globalPath) == Error.Ok)
                {
                    img.GenerateMipmaps(renormalize: isNormal);
                    return ImageTexture.CreateFromImage(img);
                }
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[PbrMaterialFactory] Disk PNG fallback failed for {resPath}: {ex.Message}");
        }

        var fallback = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8);
        fallback.Fill(fallbackColor);
        return ImageTexture.CreateFromImage(fallback);
    }

    private static Color ParseHexSafe(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            return Color.FromHtml(hex);
        }
        catch
        {
            return fallback;
        }
    }

    private static Shader LoadOpaqueArchShader()
    {
        if (_opaqueArchShader != null && GodotObject.IsInstanceValid(_opaqueArchShader))
            return _opaqueArchShader;

        _opaqueArchShader = LoadShaderSafe(ArchPbrShaderPath);
        return _opaqueArchShader;
    }

    private static Shader LoadBaseplateShader()
    {
        if (_baseplateShader != null && GodotObject.IsInstanceValid(_baseplateShader))
            return _baseplateShader;

        _baseplateShader = LoadShaderSafe(BaseplateShaderPath);
        return _baseplateShader;
    }

    private static Shader LoadGhostShader()
    {
        if (_ghostShader != null && GodotObject.IsInstanceValid(_ghostShader))
            return _ghostShader;

        _ghostShader = LoadShaderSafe(GhostShaderPath);
        return _ghostShader;
    }

    private static Shader LoadShaderSafe(string resPath)
    {
        if (ResourceLoader.Exists(resPath))
        {
            var sh = ResourceLoader.Load<Shader>(resPath);
            if (sh != null) return sh;
        }

        string globalPath = ProjectSettings.GlobalizePath(resPath);
        var runtimeShader = new Shader();
        if (System.IO.File.Exists(globalPath))
        {
            runtimeShader.Code = System.IO.File.ReadAllText(globalPath);
        }
        else
        {
            runtimeShader.Code = "shader_type spatial; void fragment() { ALBEDO = vec3(0.75); }";
        }
        return runtimeShader;
    }

    /// <summary>
    /// Companion refractive &amp; Fresnel-reflective architectural glazing shader sharing identical
    /// uniform names with arch_pbr_slice.gdshader (supports screen-space optical refraction,
    /// sharp studio sky reflections, Y-slicing, soot, wetness, and stress heatmap).
    /// </summary>
    private static Shader GetTranslucentGlassShader()
    {
        if (_translucentGlassShader != null && GodotObject.IsInstanceValid(_translucentGlassShader))
            return _translucentGlassShader;

        _translucentGlassShader = new Shader
        {
            Code = """
shader_type spatial;
render_mode blend_mix, depth_draw_always, cull_disabled, diffuse_burley, specular_schlick_ggx;

global uniform float u_slice_y;
global uniform float u_stress_view;
global uniform float u_sim_time;

instance uniform float u_char = 0.0;
instance uniform float u_soot = 0.0;
instance uniform float u_wetness = 0.0;
instance uniform float u_stress_ratio = 0.0;
instance uniform float u_damage_ratio = 0.0;
instance uniform float u_local_triplanar = 0.0;
instance uniform vec3 u_local_triplanar_offset = vec3(0.0);

uniform sampler2D u_screen_tex : hint_screen_texture, filter_linear_mipmap;
uniform sampler2D u_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_roughness_tex : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_ao_tex : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_fracture_mask_tex : hint_default_black, filter_linear_mipmap, repeat_enable;

uniform vec4 u_albedo_tint : source_color = vec4(0.75, 0.90, 0.93, 1.0);
uniform vec3 u_tex_ref_color : source_color = vec3(0.75, 0.90, 0.93);
uniform float u_roughness_mult : hint_range(0.02, 1.5) = 0.08;
uniform float u_tex_ref_roughness : hint_range(0.05, 1.0) = 0.09;
uniform float u_metallic : hint_range(0.0, 1.0) = 0.05;
uniform float u_transmission : hint_range(0.0, 1.0) = 0.76;
uniform float u_normal_strength : hint_range(0.0, 2.0) = 0.14;
uniform float u_triplanar_scale : hint_range(0.05, 6.0) = 0.5;
uniform float u_triplanar_sharpness : hint_range(1.0, 16.0) = 6.0;
uniform vec3 u_sky_refl_top : source_color = vec3(0.30, 0.62, 0.94);
uniform vec3 u_sky_refl_horizon : source_color = vec3(0.84, 0.93, 0.99);
uniform float u_sky_refl_strength : hint_range(0.2, 2.5) = 1.12;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec3 v_local_pos;
varying vec3 v_local_normal;

vec3 stress_heatmap(float ratio) {
	float r = clamp(ratio, 0.0, 1.35);
	vec3 col_safe = vec3(0.015, 0.42, 0.13);
	vec3 col_mid = vec3(0.68, 0.52, 0.01);
	vec3 col_amber = vec3(0.90, 0.22, 0.006);
	vec3 col_crit = vec3(0.86, 0.015, 0.02);
	if (r < 0.45) return mix(col_safe, col_mid, r / 0.45);
	if (r < 0.78) return mix(col_mid, col_amber, (r - 0.45) / 0.33);
	return mix(col_amber, col_crit, clamp((r - 0.78) / 0.24, 0.0, 1.0));
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_local_pos = VERTEX + u_local_triplanar_offset;
	v_local_normal = normalize(NORMAL);
}

void fragment() {
	if (v_world_pos.y > u_slice_y) {
		discard;
	}

	float use_local = step(0.5, u_local_triplanar);
	vec3 tri_pos = mix(v_world_pos, v_local_pos, use_local);
	vec3 tri_nrm = normalize(mix(v_world_normal, v_local_normal, use_local));
	vec3 p = tri_pos * u_triplanar_scale;
	vec3 w = pow(abs(tri_nrm), vec3(u_triplanar_sharpness));
	w /= max(w.x + w.y + w.z, 0.0001);

	float sx = tri_nrm.x >= 0.0 ? 1.0 : -1.0;
	float sz = tri_nrm.z >= 0.0 ? 1.0 : -1.0;
	vec2 uv_x = vec2(-sx * p.z + 0.5, -p.y);
	vec2 uv_y = vec2(p.x + 0.5, p.z + 0.5);
	vec2 uv_z = vec2(sz * p.x + 0.5, -p.y);

	float tex_rgh =
		texture(u_roughness_tex, uv_x).r * w.x +
		texture(u_roughness_tex, uv_y).r * w.y +
		texture(u_roughness_tex, uv_z).r * w.z;

	vec3 tn = (
		texture(u_normal_tex, uv_x).xyz * w.x +
		texture(u_normal_tex, uv_y).xyz * w.y +
		texture(u_normal_tex, uv_z).xyz * w.z
	) * 2.0 - 1.0;

	// Pre-break radial spiderweb cracks driven by glass_fracture_mask.png
	float crack_drive = max(clamp(u_damage_ratio, 0.0, 1.0), smoothstep(0.68, 1.0, u_stress_ratio));
	float glass_crack = 0.0;
	if (crack_drive > 0.04) {
		float fm =
			texture(u_fracture_mask_tex, uv_x).r * w.x +
			texture(u_fracture_mask_tex, uv_y).r * w.y +
			texture(u_fracture_mask_tex, uv_z).r * w.z;
		glass_crack = smoothstep(0.45 - crack_drive * 0.28, 0.86 - crack_drive * 0.16, fm) * smoothstep(0.04, 0.25, crack_drive);
	}

	vec3 view_n = normalize(NORMAL + vec3(tn.xy * u_normal_strength * 0.42, 0.0));
	vec3 view_v = normalize(VIEW);
	float ndotv = clamp(abs(dot(view_n, view_v)), 0.0, 1.0);
	float fresnel = pow(1.0 - ndotv, 2.75);

	// World-space architectural sky-to-horizon reflection along reflected ray
	vec3 view_world = normalize((INV_VIEW_MATRIX * vec4(view_v, 0.0)).xyz);
	vec3 world_n = normalize((INV_VIEW_MATRIX * vec4(view_n, 0.0)).xyz);
	vec3 refl_w = reflect(-view_world, world_n);
	float sky_t = smoothstep(-0.10, 0.58, refl_w.y);
	float horizon_sheen = exp(-pow((refl_w.y - 0.05) * 4.8, 2.0));
	vec3 sky_grad = mix(u_sky_refl_horizon * 0.72, u_sky_refl_top, sky_t);
	sky_grad = mix(sky_grad, u_sky_refl_horizon * 1.12, horizon_sheen * 0.58);

	// Real screen-space refraction of interior floors/columns/stairs behind glazing
	vec2 refr_offset = (view_n.xy * 0.014 + tn.xy * 0.008 + vec2(glass_crack * 0.018)) * u_transmission;
	vec2 refr_uv = clamp(SCREEN_UV + refr_offset, vec2(0.002), vec2(0.998));
	vec3 behind = texture(u_screen_tex, refr_uv).rgb;

	// Dark low-E smoky architectural slate-glass base (reads like modern Manhattan glass, never flat bright blue)
	vec3 tint_rel = clamp(u_albedo_tint.rgb / max(u_tex_ref_color, vec3(0.15)), vec3(0.35), vec3(1.65));
	vec3 absorb_tint = vec3(0.24, 0.36, 0.44) * tint_rel;
	vec3 deep_body = vec3(0.018, 0.042, 0.064) * tint_rel;
	vec3 sky_refl = sky_grad * u_sky_refl_strength * clamp(tint_rel, vec3(0.55), vec3(1.20));

	// Subtle interior story ceiling shadow gradient & crisp architectural sky glint
	float story_band = smoothstep(0.05, 0.85, fract(v_world_pos.y * 0.5));
	float pane_glint = smoothstep(0.72, 0.96, sin((v_world_pos.x + v_world_pos.z) * 0.90 + v_world_pos.y * 1.45) * 0.5 + 0.5);
	float edge_frost = smoothstep(0.11, 0.28, tex_rgh);

	vec3 refracted_col = mix(deep_body, behind * absorb_tint * mix(0.65, 1.0, story_band), clamp(u_transmission * 0.58, 0.0, 0.66));
	vec3 glass_col = mix(refracted_col, sky_refl, clamp(fresnel * 0.76 + 0.14, 0.0, 0.90));
	glass_col = mix(glass_col, u_sky_refl_horizon * 1.18, pane_glint * 0.26);
	glass_col = mix(glass_col, vec3(0.42, 0.52, 0.58) * tint_rel, edge_frost * 0.24);
	// Bright crystalline white spiderweb fracture lines catching light across damaged glass
	glass_col = mix(glass_col, vec3(0.88, 0.95, 1.0), glass_crack * 0.92);

	float roughness = clamp(tex_rgh * (u_roughness_mult / max(u_tex_ref_roughness, 0.05)), 0.016, 0.42);
	roughness = mix(roughness, 0.36, glass_crack);
	float soot = clamp(u_soot + u_char * 0.5, 0.0, 1.0);
	float wet = clamp(u_wetness, 0.0, 1.0);
	vec3 emission = sky_refl * (fresnel * 0.10 + pane_glint * 0.08) + vec3(0.42, 0.52, 0.58) * glass_crack;

	if (soot > 0.005) {
		glass_col = mix(glass_col, vec3(0.03, 0.03, 0.035), soot * 0.84);
		roughness = mix(roughness, 0.82, soot * 0.75);
		emission *= (1.0 - soot * 0.88);
	}
	if (wet > 0.005) {
		roughness = mix(roughness, 0.02, wet);
	}

	float alpha = clamp(0.84 + fresnel * 0.14 + soot * 0.12 + glass_crack * 0.14, 0.58, 0.98);
	float stress_blend = clamp(u_stress_view, 0.0, 1.0);
	if (stress_blend > 0.005) {
		vec3 stress_col = stress_heatmap(u_stress_ratio);
		glass_col = mix(glass_col, stress_col, stress_blend * 0.90);
		roughness = mix(roughness, 0.72, stress_blend * 0.8);
		alpha = mix(alpha, 0.85, stress_blend * 0.8);
		emission = stress_col * stress_blend * 0.18;
	}

	ALBEDO = glass_col;
	ROUGHNESS = roughness;
	METALLIC = mix(clamp(max(u_metallic, 0.20), 0.0, 1.0), 0.0, stress_blend);
	SPECULAR = mix(1.0, 0.22, stress_blend);
	CLEARCOAT = mix(1.0, 0.0, stress_blend);
	CLEARCOAT_ROUGHNESS = 0.02;
	EMISSION = emission;
	ALPHA = alpha;
}
"""
        };
        return _translucentGlassShader;
    }

    /// <summary>
    /// Infinite 520m x 520m Translucent Glowing Cyan Holographic Coordinate Field Shader (Wave 5).
    /// Surgical Tron Legacy / Blade Runner 2049 minimalism: crisp 2m minor, 8m major, 32m macro axes,
    /// subtle dissolve-frontier wireframe echo, and smooth fade into horizon depth fog.
    /// </summary>
    private static Shader GetInfiniteHologramFieldShader()
    {
        if (_hologramFieldShader != null && GodotObject.IsInstanceValid(_hologramFieldShader))
            return _hologramFieldShader;

        _hologramFieldShader = new Shader
        {
            Code = """
shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled, unshaded;

global uniform float u_sim_time;

uniform vec4 u_substrate_color : source_color = vec4(0.14, 0.30, 0.42, 1.0);
uniform vec4 u_holo_color : source_color = vec4(0.06, 0.72, 0.94, 1.0);
uniform vec4 u_accent_color : source_color = vec4(0.32, 0.92, 1.0, 1.0);
uniform vec4 u_fog_color : source_color = vec4(0.80, 0.86, 0.92, 1.0);

uniform float u_half_size = 32.0;
uniform float u_grid_size = 2.0;
uniform float u_glow_strength = 1.65;
uniform float u_substrate_alpha = 0.22;
uniform float u_line_alpha = 0.78;
uniform float u_fade_start = 82.0;
uniform float u_fade_end = 242.0;
uniform float u_ravine_active = 0.0;
uniform vec2 u_ravine_center = vec2(0.0, 0.0);
uniform vec2 u_ravine_dir = vec2(1.0, 0.0);
uniform float u_ravine_half_len = 9.5;
uniform float u_ravine_half_width = 0.0;
uniform float u_ravine_seed = 0.0;

varying vec3 v_world_pos;

float hash21(vec2 p) {
	p = fract(p * vec2(234.34, 435.345));
	p += dot(p, p + 34.23);
	return fract(p.x * p.y);
}

float aa_grid(vec2 coord, float thickness_px) {
	vec2 g = abs(fract(coord - 0.5) - 0.5);
	vec2 fw = max(fwidth(coord), vec2(0.0001));
	vec2 aa = g / (fw * thickness_px);
	return clamp(1.0 - min(min(aa.x, aa.y), 1.0), 0.0, 1.0);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	vec2 xz = v_world_pos.xz;
	if (u_ravine_active > 0.5 && u_ravine_half_width > 0.01) {
		vec2 vox_xz = (floor(xz * 8.0) + 0.5) * 0.125;
		vec2 d = normalize(u_ravine_dir);
		vec2 perp = vec2(-d.y, d.x);
		vec2 rel = vox_xz - u_ravine_center;
		float along = dot(rel, d);
		float across = dot(rel, perp);
		float norm = abs(along) / max(u_ravine_half_len, 0.1);
		if (norm < 1.0) {
			float taper = norm <= 0.62 ? 1.0 : (1.0 - smoothstep(0.62, 1.0, norm));
			float half_w = floor(u_ravine_half_width * taper * 8.0 + 0.5) * 0.125;
			float q_along = floor(along * 4.0) * 0.25;
			float zig = floor((sin(q_along * 0.85 + u_ravine_seed) * 0.58 + sin(q_along * 2.15 - u_ravine_seed * 1.7) * 0.26) * 8.0 + 0.5) * 0.125;
			if (half_w >= 0.06 && abs(across - zig) <= half_w + 0.35) {
				discard;
			}
		}
	}
	float radial = length(xz);
	float d_box = max(abs(xz.x), abs(xz.y));

	float horizon_fade = 1.0 - smoothstep(u_fade_start, u_fade_end, radial);
	if (horizon_fade <= 0.002) {
		discard;
	}

	// Surgical architectural 2m minor, 8m major, and 32m macro holographic coordinate lattices
	vec2 cell_2m = (xz + vec2(u_grid_size * 0.5)) / u_grid_size;
	vec2 cell_8m = cell_2m * 0.25;
	vec2 cell_32m = cell_2m * 0.0625;

	float g_minor = aa_grid(cell_2m, 0.85);
	float g_major = aa_grid(cell_8m, 1.30);
	float g_macro = aa_grid(cell_32m, 1.75);

	// Delicate diagonal accent strictly localized to the narrow concrete dissolve halo (zero noisy outer crosshatch)
	vec2 rot45 = vec2(xz.x + xz.y, xz.x - xz.y) / (u_grid_size * 2.828427);
	float g_diag = aa_grid(rot45, 0.72);

	// Crisp minimalist '+' intersection ticks at 8.0m holodeck nodes
	vec2 local8 = abs(fract(cell_8m - 0.5) - 0.5);
	float cross_node = (1.0 - smoothstep(0.010, 0.020, min(local8.x, local8.y)))
		* (1.0 - smoothstep(0.042, 0.064, max(local8.x, local8.y)));

	// Smooth outward scanning pulse ring + gentle data-wave shimmer
	float wave_dist = max(0.0, d_box - (u_half_size - 4.0));
	float scan_ring = smoothstep(0.94, 1.0, sin(wave_dist * 0.22 - u_sim_time * 1.35) * 0.5 + 0.5);
	float fine_wave = 0.78 + 0.22 * sin(wave_dist * 0.45 - u_sim_time * 2.1 + sin(xz.x * 0.06) * 1.2);

	vec2 tile_id = floor(cell_2m);
	float tile_h = hash21(tile_id + vec2(11.7, 29.3));
	float frontier_band = exp(-pow((d_box - (u_half_size + 1.5)) / 6.5, 2.0));
	float data_cell = smoothstep(0.74, 0.98, sin(u_sim_time * (1.1 + tile_h * 2.2) + tile_h * 18.0) * 0.5 + 0.5)
		* (0.14 + frontier_band * 0.75);

	// Frontier wireframe echo seamlessly bridges dissolved concrete tiles into the outer coordinate plane
	float frontier_wire = frontier_band * (g_minor * 0.85 + g_diag * 0.14);

	float near_detail = 1.0 - smoothstep(48.0, 128.0, radial);
	float line_energy =
		g_minor * (0.26 * near_detail + 0.06)
		+ g_major * 0.72
		+ g_macro * 0.96
		+ cross_node * 1.15 * near_detail
		+ frontier_wire * 1.05
		+ scan_ring * (0.40 * g_major + 0.20 * g_minor + 0.06);

	vec3 line_col = mix(u_holo_color.rgb, u_accent_color.rgb, clamp(g_major * 0.40 + cross_node * 0.65 + frontier_band * 0.50 + scan_ring * 0.45, 0.0, 1.0));
	vec3 substrate = u_substrate_color.rgb + u_holo_color.rgb * (data_cell * 0.22 + frontier_band * 0.16 + scan_ring * 0.08);

	float line_mask = clamp(line_energy, 0.0, 1.0);
	vec3 col = mix(substrate, line_col * u_glow_strength * fine_wave, line_mask);

	float fog_t = smoothstep(66.0, 212.0, radial);
	col = mix(col, u_fog_color.rgb, fog_t * 0.78);

	float alpha = mix(u_substrate_alpha + data_cell * 0.10 + frontier_band * 0.14, u_line_alpha, line_mask);
	alpha = clamp(alpha * horizon_fade, 0.0, 0.95);

	ALBEDO = col;
	ALPHA = alpha;
}
"""
        };
        return _hologramFieldShader;
    }
}
