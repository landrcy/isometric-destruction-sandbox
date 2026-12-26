shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_disabled, diffuse_burley, specular_schlick_ggx;

// Global parameters declared in project.godot [shader_globals]
global uniform float u_slice_y;
global uniform float u_stress_view;
global uniform float u_sim_time;

// Per-instance dynamic simulation state (set via MeshInstance3D.SetInstanceShaderParameter)
instance uniform float u_char = 0.0;
instance uniform float u_soot = 0.0;
instance uniform float u_wetness = 0.0;
instance uniform float u_stress_ratio = 0.0;
instance uniform float u_local_triplanar = 0.0;

// Shared PBR material uniforms (live-updated by PbrMaterialFactory from MaterialSpec)
uniform sampler2D u_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_roughness_tex : hint_default_white, filter_linear_mipmap, repeat_enable;

uniform vec4 u_albedo_tint : source_color = vec4(1.0, 1.0, 1.0, 1.0);
uniform vec3 u_tex_ref_color : source_color = vec3(1.0, 1.0, 1.0);
uniform float u_roughness_mult : hint_range(0.02, 1.5) = 0.84;
uniform float u_tex_ref_roughness : hint_range(0.05, 1.0) = 0.80;
uniform float u_metallic : hint_range(0.0, 1.0) = 0.0;
uniform float u_transmission : hint_range(0.0, 1.0) = 0.0;
uniform float u_normal_strength : hint_range(0.0, 2.0) = 0.7;
uniform float u_triplanar_scale : hint_range(0.05, 4.0) = 0.5;
uniform float u_triplanar_sharpness : hint_range(1.0, 16.0) = 6.0;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec3 v_local_pos;
varying vec3 v_local_normal;

float hash31(vec3 p) {
	p = fract(p * 0.1031);
	p += dot(p, p.yzx + 33.33);
	return fract((p.x + p.y) * p.z);
}

float noise3(vec3 p) {
	vec3 i = floor(p);
	vec3 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);

	float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
	float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
	float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
	float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
	float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
	float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
	float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
	float n111 = hash31(i + vec3(1.0, 1.0, 1.0));

	float nx00 = mix(n000, n100, f.x);
	float nx10 = mix(n010, n110, f.x);
	float nx01 = mix(n001, n101, f.x);
	float nx11 = mix(n011, n111, f.x);
	float nxy0 = mix(nx00, nx10, f.y);
	float nxy1 = mix(nx01, nx11, f.y);
	return mix(nxy0, nxy1, f.z);
}

float fbm3(vec3 p) {
	float val = 0.0;
	float amp = 0.55;
	val += amp * noise3(p);
	p = p * 2.07 + vec3(13.1, 7.7, 19.3);
	amp *= 0.5;
	val += amp * noise3(p);
	p = p * 2.03 + vec3(5.3, 17.9, 3.1);
	amp *= 0.5;
	val += amp * noise3(p);
	return val;
}

vec3 stress_heatmap(float ratio) {
	// Deep, saturated linear-space engineering colors so ACES tonemapping + bright studio sun
	// render crisp vivid Emerald -> Gold -> Amber -> Crimson instead of pale pastel wash.
	float r = clamp(ratio, 0.0, 1.35);
	vec3 col_safe = vec3(0.015, 0.42, 0.13);    // Deep studio emerald green
	vec3 col_mid = vec3(0.68, 0.52, 0.01);      // Saturated architectural gold
	vec3 col_amber = vec3(0.90, 0.22, 0.006);   // Vivid warning amber-orange
	vec3 col_crit = vec3(0.86, 0.015, 0.02);    // High-alert crimson red

	if (r < 0.45) {
		return mix(col_safe, col_mid, r / 0.45);
	} else if (r < 0.78) {
		return mix(col_mid, col_amber, (r - 0.45) / 0.33);
	} else {
		return mix(col_amber, col_crit, clamp((r - 0.78) / 0.24, 0.0, 1.0));
	}
}

vec3 apply_material_tint(vec3 tex_albedo, vec3 tint_rgb, vec3 ref_rgb) {
	// When tint matches the texture's authored reference color, preserve full multi-tone detail
	// (e.g. pale neutral mortar on terracotta brick) with crisp Houdini PBR micro-contrast.
	// When the user edits AlbedoHex in Material & Stress Studio, shift smoothly via luminance.
	float shift = clamp(length(tint_rgb - ref_rgb) * 2.4, 0.0, 1.0);
	vec3 rel_tinted = tex_albedo * (tint_rgb / max(ref_rgb, vec3(0.08)));
	float tex_lum = dot(tex_albedo, vec3(0.299, 0.587, 0.114));
	float ref_lum = max(dot(ref_rgb, vec3(0.299, 0.587, 0.114)), 0.08);
	vec3 lum_tinted = tint_rgb * clamp(tex_lum / ref_lum, 0.20, 1.85);
	vec3 result = clamp(mix(rel_tinted, lum_tinted, shift), vec3(0.0), vec3(1.0));

	// Gentle studio contrast boost (deepens mortar/grooves/tie-holes & enriches warm/cool albedo)
	float lum = max(dot(result, vec3(0.299, 0.587, 0.114)), 0.001);
	vec3 contrasted = pow(result, vec3(1.12));
	float sat_boost = 1.08;
	vec3 final_col = mix(vec3(pow(lum, 1.12)), contrasted, sat_boost);
	return clamp(final_col, vec3(0.0), vec3(1.0));
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_local_pos = VERTEX;
	v_local_normal = normalize(NORMAL);
}

void fragment() {
	// Horizontal architectural Y-layer clipping
	if (v_world_pos.y > u_slice_y) {
		discard;
	}

	float stress_blend = clamp(u_stress_view, 0.0, 1.0);
	vec3 stress_col = stress_heatmap(u_stress_ratio);

	if (!FRONT_FACING) {
		// Clean dark architectural cutaway cross-section on sliced interior backfaces
		float cut_edge = smoothstep(0.09, 0.0, u_slice_y - v_world_pos.y);
		vec3 cut_base = vec3(0.075, 0.085, 0.105);
		vec3 cut_rim = vec3(0.25, 0.29, 0.35);
		vec3 cut_col = mix(cut_base, cut_rim, cut_edge * 0.72);

		if (stress_blend > 0.005) {
			cut_col = mix(cut_col, stress_col * 0.65, stress_blend * 0.78);
		}

		ALBEDO = cut_col;
		ROUGHNESS = 0.94;
		METALLIC = 0.0;
		SPECULAR = 0.22;
		EMISSION = stress_col * (stress_blend * 0.16);
	} else {
		float use_local = step(0.5, u_local_triplanar);
		vec3 tri_pos = mix(v_world_pos, v_local_pos, use_local);
		vec3 tri_nrm = normalize(mix(v_world_normal, v_local_normal, use_local));

		vec3 p = tri_pos * u_triplanar_scale;
		vec3 w = pow(abs(tri_nrm), vec3(u_triplanar_sharpness));
		w /= max(w.x + w.y + w.z, 0.0001);

		float sx = tri_nrm.x >= 0.0 ? 1.0 : -1.0;
		float sz = tri_nrm.z >= 0.0 ? 1.0 : -1.0;

		// Upright architectural triplanar UV projections
		vec2 uv_x = vec2(-sx * p.z, -p.y);
		vec2 uv_y = vec2(p.x, p.z);
		vec2 uv_z = vec2(sz * p.x, -p.y);

		// Triplanar Albedo & Roughness
		vec3 tex_albedo =
			texture(u_albedo_tex, uv_x).rgb * w.x +
			texture(u_albedo_tex, uv_y).rgb * w.y +
			texture(u_albedo_tex, uv_z).rgb * w.z;

		float tex_rough =
			texture(u_roughness_tex, uv_x).r * w.x +
			texture(u_roughness_tex, uv_y).r * w.y +
			texture(u_roughness_tex, uv_z).r * w.z;

		// Triplanar OpenGL Normal Map (Whiteout world/local blend) with crisp architectural relief
		float wet = clamp(u_wetness, 0.0, 1.0);
		float n_str = u_normal_strength * 1.28 * mix(1.0, 0.52, wet);

		vec3 tx = texture(u_normal_tex, uv_x).xyz * 2.0 - 1.0;
		vec3 ty = texture(u_normal_tex, uv_y).xyz * 2.0 - 1.0;
		vec3 tz = texture(u_normal_tex, uv_z).xyz * 2.0 - 1.0;
		tx.xy *= n_str;
		ty.xy *= n_str;
		tz.xy *= n_str;

		vec3 n_x = normalize(vec3(tri_nrm.x, tri_nrm.y + tx.y, tri_nrm.z - sx * tx.x));
		vec3 n_y = normalize(vec3(tri_nrm.x + ty.x, tri_nrm.y, tri_nrm.z - ty.y));
		vec3 n_z = normalize(vec3(tri_nrm.x + sz * tz.x, tri_nrm.y + tz.y, tri_nrm.z));

		vec3 blended_n = normalize(n_x * w.x + n_y * w.y + n_z * w.z);
		vec3 world_n = use_local > 0.5
			? normalize((MODEL_MATRIX * vec4(blended_n, 0.0)).xyz)
			: blended_n;
		NORMAL = normalize((VIEW_MATRIX * vec4(world_n, 0.0)).xyz);

		// Base calibrated PBR parameters
		vec3 albedo = apply_material_tint(tex_albedo, u_albedo_tint.rgb, u_tex_ref_color);
		float roughness = clamp(
			tex_rough * (u_roughness_mult / max(u_tex_ref_roughness, 0.06)),
			0.04,
			1.0
		);
		float metallic = clamp(u_metallic, 0.0, 1.0);
		float specular = 0.5;
		vec3 emission = vec3(0.0);

		// Architectural Studio Ambient-Occlusion Edge & Contact Shading:
		// 1. Subtle ground-contact AO where pieces rest on the Y=0 floating baseplate
		// 2. Micro-cavity AO from normal perturbation + crisp face-edge bevel highlight
		float ground_contact = mix(0.76, 1.0, smoothstep(0.0, 0.34, max(v_world_pos.y, 0.0)));
		float normal_cavity = clamp(1.0 - (length(tx.xy) * w.x + length(ty.xy) * w.y + length(tz.xy) * w.z) * 0.28, 0.72, 1.0);
		float hemi_ao = mix(0.82, 1.0, smoothstep(-0.4, 0.85, world_n.y));
		// Subtle chamfer edge bevel catch-light where normal transitions between cardinal axes
		float bevel_edge = clamp((1.0 - max(max(abs(v_world_normal.x), abs(v_world_normal.y)), abs(v_world_normal.z))) * 2.2, 0.0, 1.0);
		float ao_factor = ground_contact * normal_cavity * hemi_ao;
		albedo *= ao_factor;
		albedo = mix(albedo, min(albedo * 1.16 + vec3(0.025), vec3(1.0)), bevel_edge * 0.42);
		AO = clamp(ao_factor, 0.55, 1.0);

		// Vivid reflective glazing sheen if opaque shader is used with u_transmission > 0
		if (u_transmission > 0.01) {
			float ndotv = clamp(abs(dot(NORMAL, VIEW)), 0.0, 1.0);
			float fresnel = pow(1.0 - ndotv, 3.0);
			vec3 deep_glass = mix(albedo, vec3(0.08, 0.24, 0.34), u_transmission * 0.75);
			vec3 sky_refl = vec3(0.68, 0.90, 0.98);
			albedo = mix(deep_glass, sky_refl, fresnel * 0.78);
			specular = mix(specular, 0.95, u_transmission);
			CLEARCOAT = u_transmission * 0.95;
			CLEARCOAT_ROUGHNESS = 0.04;
		}

		// Soot accumulation near fires (organic smoke-swept darkening on masonry/concrete/steel)
		float soot = clamp(u_soot, 0.0, 1.0);
		if (soot > 0.005) {
			float soot_noise = fbm3(tri_pos * 1.45 + vec3(0.0, -0.35, 0.0));
			float soot_mask = clamp(soot * (0.55 + soot_noise * 0.85), 0.0, 1.0);
			albedo = mix(albedo, vec3(0.025, 0.023, 0.022), soot_mask * 0.90);
			roughness = mix(roughness, 0.95, soot_mask * 0.85);
			metallic *= (1.0 - soot_mask * 0.85);
		}

		// Burning wood charring + incandescent orange ember cracks at active burn front
		float char_amt = clamp(u_char, 0.0, 1.0);
		if (char_amt > 0.005) {
			float macro_burn = fbm3(tri_pos * 1.85);
			float crack_field = fbm3(tri_pos * 7.8 + vec3(4.2, 1.9, 8.7));
			float cracks = 1.0 - smoothstep(0.03, 0.16, abs(crack_field - 0.5));

			// Burn frontier sweeps organically across the piece as u_char rises 0 -> 1
			float burn_threshold = char_amt * 1.35 - 0.15;
			float char_mask = smoothstep(burn_threshold - 0.22, burn_threshold + 0.05, 1.0 - macro_burn);
			char_mask = clamp(max(char_mask, char_amt * 0.72), 0.0, 1.0);

			// Charred alligator carbon wood
			vec3 charcoal_col = vec3(0.015, 0.013, 0.012) * (0.75 + 0.5 * (1.0 - cracks));
			albedo = mix(albedo, charcoal_col, char_mask * 0.96);
			roughness = mix(roughness, 0.94, char_mask);
			metallic *= (1.0 - char_mask);

			// Glowing incandescent ember cracks strongest at the active burn edge
			float burn_edge_band = exp(-pow((1.0 - macro_burn - burn_threshold) * 4.2, 2.0));
			float active_burn = smoothstep(0.03, 0.18, char_amt) * (1.0 - smoothstep(0.88, 1.0, char_amt) * 0.45);
			float ember_flicker = 0.78 + 0.22 * sin(u_sim_time * 9.5 + tri_pos.x * 5.0 + tri_pos.y * 7.0 + tri_pos.z * 4.0);
			float dry_factor = 1.0 - smoothstep(0.05, 0.45, wet);

			float ember_core = cracks * (burn_edge_band * 1.2 + char_mask * 0.45) * active_burn * ember_flicker * dry_factor;
			float ember_rim = burn_edge_band * active_burn * 0.38 * ember_flicker * dry_factor;

			vec3 ember_hdr = vec3(4.8, 1.30, 0.12) * ember_core + vec3(2.1, 0.34, 0.03) * ember_rim;
			emission += ember_hdr;
		}

		// Water wetness: darkens porous albedo slightly + glossy wet sheen (roughness -> 0.14)
		if (wet > 0.005) {
			float porous = 1.0 - metallic * 0.65;
			albedo *= mix(1.0, 0.56, wet * porous);
			roughness = mix(roughness, 0.14, wet);
			specular = mix(specular, 0.76, wet);
		}

		// Structural Stress Heatmap Overlay (toggled globally via V -> u_stress_view)
		if (stress_blend > 0.005) {
			// Keep crisp architectural shading & bevel depth while delivering saturated Green -> Amber -> Red
			float shade_relief = clamp(ao_factor * (0.76 + normal_cavity * 0.24), 0.58, 1.04);
			vec3 shaded_stress = stress_col * shade_relief;
			albedo = mix(albedo, shaded_stress, stress_blend * 0.92);
			roughness = mix(roughness, 0.78, stress_blend * 0.85);
			metallic *= (1.0 - stress_blend * 0.92);
			specular = mix(specular, 0.18, stress_blend);

			// Saturated readable glow + rapid pulse when load ratio nears or exceeds failure threshold
			float crit_pulse = smoothstep(0.84, 1.04, u_stress_ratio) * (0.60 + 0.40 * sin(u_sim_time * 8.5));
			emission += stress_col * stress_blend * (0.14 + crit_pulse * 0.65);
		}

		ALBEDO = albedo;
		ROUGHNESS = roughness;
		METALLIC = metallic;
		SPECULAR = specular;
		EMISSION = emission;
	}
}
