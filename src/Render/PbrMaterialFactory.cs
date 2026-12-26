using System;
using System.Collections.Generic;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Render;

/// <summary>
/// Caches and builds live-tunable Godot 4 PBR ShaderMaterials for all architectural
/// materials (including user-cloned custom materials from the F1 Material &amp; Stress Studio),
/// translucent glazing variants, floating baseplate slab, and Fresnel ghost previews.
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
        Color ReferenceColor,
        float ReferenceRoughness,
        float DefaultTriplanarScale
    );

    private static readonly Dictionary<string, ShaderMaterial> MaterialCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<StabilityPreviewState, ShaderMaterial> GhostCache = new();

    private static readonly Dictionary<string, TextureSet> TextureCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static Shader? _opaqueArchShader;
    private static Shader? _translucentGlassShader;
    private static Shader? _baseplateShader;
    private static Shader? _ghostShader;
    private static ShaderMaterial? _baseplateMaterial;

    /// <summary>
    /// Returns the shared cached ShaderMaterial for a MaterialSpec (updating it if newly created).
    /// Supports both the 5 built-in architectural materials and any custom materials created in F1.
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

        ApplySpecToMaterial(mat, spec);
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
    /// Returns the translucent architectural glass ShaderMaterial used by Window Wall glass panes.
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
                mat.SetShaderParameter("u_tint_color", new Color(0.14f, 0.79f, 0.96f, 1.0f)); // Studio Cyan
                mat.SetShaderParameter("u_fresnel_power", 2.2f);
                mat.SetShaderParameter("u_alpha", 0.30f);
                mat.SetShaderParameter("u_scanline_density", 13.0f);
                mat.SetShaderParameter("u_scanline_speed", 1.8f);
                mat.SetShaderParameter("u_pulse_speed", 2.0f);
                mat.SetShaderParameter("u_edge_boost", 1.85f);
                break;

            case StabilityPreviewState.NearLimit:
                mat.SetShaderParameter("u_tint_color", new Color(0.98f, 0.66f, 0.14f, 1.0f)); // Warning Amber
                mat.SetShaderParameter("u_fresnel_power", 2.0f);
                mat.SetShaderParameter("u_alpha", 0.36f);
                mat.SetShaderParameter("u_scanline_density", 16.0f);
                mat.SetShaderParameter("u_scanline_speed", 2.8f);
                mat.SetShaderParameter("u_pulse_speed", 4.2f);
                mat.SetShaderParameter("u_edge_boost", 2.05f);
                break;

            case StabilityPreviewState.WillCollapse:
                mat.SetShaderParameter("u_tint_color", new Color(0.96f, 0.20f, 0.18f, 1.0f)); // Critical Red
                mat.SetShaderParameter("u_fresnel_power", 1.8f);
                mat.SetShaderParameter("u_alpha", 0.42f);
                mat.SetShaderParameter("u_scanline_density", 20.0f);
                mat.SetShaderParameter("u_scanline_speed", 4.2f);
                mat.SetShaderParameter("u_pulse_speed", 7.5f);
                mat.SetShaderParameter("u_edge_boost", 2.35f);
                break;

            case StabilityPreviewState.Blocked:
            default:
                mat.SetShaderParameter("u_tint_color", new Color(0.72f, 0.22f, 0.28f, 1.0f)); // Muted Blocked Crimson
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
    /// Returns the shared ShaderMaterial for the Floating Architectural Baseplate.
    /// </summary>
    public static ShaderMaterial GetBaseplateMaterial(float halfSizeMeters = 32.0f)
    {
        if (_baseplateMaterial == null || !GodotObject.IsInstanceValid(_baseplateMaterial))
        {
            var tex = GetTextureSet("baseplate");
            _baseplateMaterial = new ShaderMaterial
            {
                Shader = LoadBaseplateShader()
            };
            _baseplateMaterial.SetShaderParameter("u_albedo_tex", tex.Albedo);
            _baseplateMaterial.SetShaderParameter("u_normal_tex", tex.Normal);
            _baseplateMaterial.SetShaderParameter("u_roughness_tex", tex.Roughness);
            _baseplateMaterial.SetShaderParameter("u_grid_size", 2.0f);
            _baseplateMaterial.SetShaderParameter("u_tex_scale", 0.125f);
            _baseplateMaterial.SetShaderParameter("u_normal_strength", 0.55f);
        }

        _baseplateMaterial.SetShaderParameter("u_half_size", halfSizeMeters);
        return _baseplateMaterial;
    }

    /// <summary>
    /// Refreshes every cached material in place from the live SandboxDataCatalog so editing
    /// sliders in the F1 Material &amp; Stress Studio updates all standing pieces and shards immediately.
    /// </summary>
    public static void RefreshAll(SandboxDataCatalog catalog)
    {
        if (catalog == null) return;

        foreach (var spec in catalog.Materials.Values)
        {
            if (MaterialCache.TryGetValue(spec.Id, out var cached) && GodotObject.IsInstanceValid(cached))
            {
                ApplySpecToMaterial(cached, spec);
            }
            else
            {
                // Pre-warm newly created custom materials so they are instantly ready on placement
                GetMaterial(spec);
            }
        }
    }

    /// <summary>
    /// Clears cached ShaderMaterials and textures (e.g. during scene teardown or full reset).
    /// </summary>
    public static void ClearCache()
    {
        MaterialCache.Clear();
        GhostCache.Clear();
        TextureCache.Clear();
        _baseplateMaterial = null;
        _opaqueArchShader = null;
        _translucentGlassShader = null;
        _baseplateShader = null;
        _ghostShader = null;
    }

    private static void ApplySpecToMaterial(ShaderMaterial mat, MaterialSpec spec)
    {
        bool isTranslucent = spec.Transmission > 0.05f;
        Shader targetShader = isTranslucent ? GetTranslucentGlassShader() : LoadOpaqueArchShader();
        if (mat.Shader != targetShader)
        {
            mat.Shader = targetShader;
        }

        string family = ResolveTextureFamily(spec);
        TextureSet tex = GetTextureSet(family);
        Color tint = ParseHexSafe(spec.AlbedoHex, tex.ReferenceColor);

        mat.SetShaderParameter("u_albedo_tex", tex.Albedo);
        mat.SetShaderParameter("u_normal_tex", tex.Normal);
        mat.SetShaderParameter("u_roughness_tex", tex.Roughness);

        mat.SetShaderParameter("u_albedo_tint", tint);
        mat.SetShaderParameter("u_tex_ref_color", tex.ReferenceColor);
        mat.SetShaderParameter("u_roughness_mult", Mathf.Clamp(spec.Roughness, 0.02f, 1.0f));
        mat.SetShaderParameter("u_tex_ref_roughness", tex.ReferenceRoughness);
        mat.SetShaderParameter("u_metallic", Mathf.Clamp(spec.Metallic, 0.0f, 1.0f));
        mat.SetShaderParameter("u_transmission", Mathf.Clamp(spec.Transmission, 0.0f, 1.0f));
        mat.SetShaderParameter("u_normal_strength", Mathf.Clamp(spec.NormalStrength, 0.0f, 2.0f));
        mat.SetShaderParameter("u_triplanar_scale", tex.DefaultTriplanarScale);
        mat.SetShaderParameter("u_triplanar_sharpness", 6.0f);
    }

    private static string ResolveTextureFamily(MaterialSpec spec)
    {
        if (IsKnownFamily(spec.Id)) return spec.Id.ToLowerInvariant();
        if (IsKnownFamily(spec.AudioBankId)) return spec.AudioBankId.ToLowerInvariant();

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

    private static bool IsKnownFamily(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        return id.Equals("wood", StringComparison.OrdinalIgnoreCase)
            || id.Equals("brick", StringComparison.OrdinalIgnoreCase)
            || id.Equals("concrete", StringComparison.OrdinalIgnoreCase)
            || id.Equals("steel", StringComparison.OrdinalIgnoreCase)
            || id.Equals("glass", StringComparison.OrdinalIgnoreCase)
            || id.Equals("baseplate", StringComparison.OrdinalIgnoreCase);
    }

    private static TextureSet GetTextureSet(string family)
    {
        string key = family.ToLowerInvariant();
        if (TextureCache.TryGetValue(key, out var cached)
            && GodotObject.IsInstanceValid(cached.Albedo)
            && GodotObject.IsInstanceValid(cached.Normal)
            && GodotObject.IsInstanceValid(cached.Roughness))
        {
            return cached;
        }

        // Reference colors match SandboxDataCatalog defaults + generated 512x512 PNG means
        (Color refColor, float refRough, float triScale) = key switch
        {
            "wood" => (Color.FromHtml("#B78A5B"), 0.735f, 0.52f),
            "brick" => (Color.FromHtml("#A95541"), 0.881f, 0.55f),
            "concrete" => (Color.FromHtml("#9EA4AA"), 0.824f, 0.48f),
            "steel" => (Color.FromHtml("#48525E"), 0.348f, 0.55f),
            "glass" => (Color.FromHtml("#BFE5EE"), 0.102f, 0.50f),
            "baseplate" => (Color.FromHtml("#E8EBEF"), 0.651f, 0.125f),
            _ => (Color.FromHtml("#9EA4AA"), 0.824f, 0.50f)
        };

        Texture2D albedo = LoadTextureSafe($"{TextureRoot}/{key}_albedo.png", refColor, isNormal: false);
        Texture2D normal = LoadTextureSafe($"{TextureRoot}/{key}_normal.png", new Color(0.5f, 0.5f, 1.0f), isNormal: true);
        Texture2D roughness = LoadTextureSafe($"{TextureRoot}/{key}_roughness.png", new Color(refRough, refRough, refRough), isNormal: false);

        var set = new TextureSet(albedo, normal, roughness, refColor, refRough, triScale);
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

        // Direct PNG disk load fallback (ensures textures work immediately even before Godot Editor import scan)
        try
        {
            string globalPath = ProjectSettings.GlobalizePath(resPath);
            if (System.IO.File.Exists(globalPath))
            {
                var img = new Image();
                if (img.Load(globalPath) == Error.Ok)
                {
                    if (!isNormal) img.GenerateMipmaps();
                    else img.GenerateMipmaps(true);
                    return ImageTexture.CreateFromImage(img);
                }
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[PbrMaterialFactory] Disk PNG fallback failed for {resPath}: {ex.Message}");
        }

        // Solid 4x4 fallback texture so rendering never crashes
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
    /// Companion translucent glazing shader sharing identical uniform names with arch_pbr_slice.gdshader.
    /// Kept separate from the opaque shader so concrete/wood/brick/steel retain full Forward+ SSAO
    /// and early-Z depth prepass while architectural glass renders with glossy Fresnel translucency.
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
instance uniform float u_local_triplanar = 0.0;

uniform sampler2D u_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_roughness_tex : hint_default_white, filter_linear_mipmap, repeat_enable;

uniform vec4 u_albedo_tint : source_color = vec4(0.75, 0.90, 0.93, 1.0);
uniform vec3 u_tex_ref_color : source_color = vec3(0.75, 0.90, 0.93);
uniform float u_roughness_mult : hint_range(0.02, 1.5) = 0.08;
uniform float u_tex_ref_roughness : hint_range(0.05, 1.0) = 0.102;
uniform float u_metallic : hint_range(0.0, 1.0) = 0.05;
uniform float u_transmission : hint_range(0.0, 1.0) = 0.76;
uniform float u_normal_strength : hint_range(0.0, 2.0) = 0.12;
uniform float u_triplanar_scale : hint_range(0.05, 4.0) = 0.5;
uniform float u_triplanar_sharpness : hint_range(1.0, 16.0) = 6.0;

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
	v_local_pos = VERTEX;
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
	vec2 uv_x = vec2(-sx * p.z, -p.y);
	vec2 uv_y = vec2(p.x, p.z);
	vec2 uv_z = vec2(sz * p.x, -p.y);

	vec3 tex_alb =
		texture(u_albedo_tex, uv_x).rgb * w.x +
		texture(u_albedo_tex, uv_y).rgb * w.y +
		texture(u_albedo_tex, uv_z).rgb * w.z;

	float tex_rgh =
		texture(u_roughness_tex, uv_x).r * w.x +
		texture(u_roughness_tex, uv_y).r * w.y +
		texture(u_roughness_tex, uv_z).r * w.z;

	vec3 view_n = normalize(NORMAL);
	vec3 view_v = normalize(VIEW);
	float ndotv = clamp(abs(dot(view_n, view_v)), 0.0, 1.0);
	float fresnel = pow(1.0 - ndotv, 2.35);

	// Architectural curtain-wall glass: deep cool reflective steel-teal body transitioning
	// to crisp sky-cyan grazing Fresnel + subtle diagonal Houdini studio sky reflection glint
	vec3 tint_rel = u_albedo_tint.rgb / max(u_tex_ref_color, vec3(0.15));
	vec3 deep_body = vec3(0.055, 0.175, 0.255) * clamp(tint_rel, vec3(0.35), vec3(1.65));
	vec3 sky_fresnel = vec3(0.42, 0.78, 0.94) * clamp(tint_rel, vec3(0.45), vec3(1.4));

	// Subtle diagonal architectural reflection streak across glazing panes
	float diag_band = smoothstep(0.62, 0.94, sin((v_world_pos.x + v_world_pos.z) * 1.15 + v_world_pos.y * 1.65) * 0.5 + 0.5);
	float edge_frost = smoothstep(0.10, 0.26, tex_rgh);

	vec3 albedo = mix(deep_body, sky_fresnel, clamp(fresnel * 0.85 + 0.18, 0.0, 1.0));
	albedo = mix(albedo, vec3(0.76, 0.92, 0.98), diag_band * 0.24);
	albedo = mix(albedo, tex_alb * vec3(0.78, 0.88, 0.92), edge_frost * 0.35);

	float roughness = clamp(tex_rgh * (u_roughness_mult / max(u_tex_ref_roughness, 0.05)), 0.025, 0.55);
	float soot = clamp(u_soot + u_char * 0.5, 0.0, 1.0);
	float wet = clamp(u_wetness, 0.0, 1.0);
	vec3 emission = sky_fresnel * (fresnel * 0.14 + diag_band * 0.07);

	if (soot > 0.005) {
		albedo = mix(albedo, vec3(0.04, 0.04, 0.045), soot * 0.78);
		roughness = mix(roughness, 0.82, soot * 0.75);
		emission *= (1.0 - soot * 0.85);
	}
	if (wet > 0.005) {
		roughness = mix(roughness, 0.03, wet);
	}

	float alpha = clamp(0.48 + (1.0 - u_transmission) * 0.36 + fresnel * 0.38 + edge_frost * 0.14 + soot * 0.30, 0.42, 0.94);

	float stress_blend = clamp(u_stress_view, 0.0, 1.0);
	if (stress_blend > 0.005) {
		vec3 stress_col = stress_heatmap(u_stress_ratio);
		albedo = mix(albedo, stress_col, stress_blend * 0.88);
		roughness = mix(roughness, 0.72, stress_blend * 0.8);
		alpha = mix(alpha, 0.78, stress_blend * 0.80);
		emission = stress_col * stress_blend * 0.18;
	}

	ALBEDO = albedo;
	ROUGHNESS = roughness;
	METALLIC = mix(clamp(max(u_metallic, 0.16), 0.0, 1.0), 0.0, stress_blend);
	SPECULAR = mix(0.95, 0.22, stress_blend);
	CLEARCOAT = mix(0.95, 0.0, stress_blend);
	CLEARCOAT_ROUGHNESS = 0.03;
	EMISSION = emission;
	ALPHA = alpha;
}
"""
        };
        return _translucentGlassShader;
    }
}
