shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_disabled, diffuse_burley, specular_schlick_ggx;

// Wave 8 Reference-Driven Photographic 2K PBR Shader + Texture-Guided Pre-Break Cracks
// Supports 2K Albedo/Normal/Roughness/AO + Pixel-Exact Fracture Seam Masks (u_fracture_mask_tex),
// u_local_triplanar_offset for pixel-locked continuity on recentered fractured shards,
// u_damage_ratio pre-break seam cracking, micro-parallax depth, macro weathering,
// Y-layer CAD slicing, matte jet-black wood charring, soot, wetness, and stress heatmap.

global uniform float u_slice_y;
global uniform float u_stress_view;
global uniform float u_sim_time;

// Per-instance dynamic simulation state (set via MeshInstance3D.SetInstanceShaderParameter)
instance uniform float u_char = 0.0;
instance uniform float u_soot = 0.0;
instance uniform float u_wetness = 0.0;
instance uniform float u_stress_ratio = 0.0;
instance uniform float u_damage_ratio = 0.0;
instance uniform float u_local_triplanar = 0.0;
instance uniform vec3 u_local_triplanar_offset = vec3(0.0);

// Shared 2K PBR material textures & parameters (live-updated by PbrMaterialFactory)
uniform sampler2D u_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_roughness_tex : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_ao_tex : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_fracture_mask_tex : hint_default_black, filter_linear_mipmap, repeat_enable;

uniform vec4 u_albedo_tint : source_color = vec4(1.0, 1.0, 1.0, 1.0);
uniform vec3 u_tex_ref_color : source_color = vec3(1.0, 1.0, 1.0);
uniform float u_roughness_mult : hint_range(0.02, 1.5) = 0.84;
uniform float u_tex_ref_roughness : hint_range(0.05, 1.0) = 0.80;
uniform float u_metallic : hint_range(0.0, 1.0) = 0.0;
uniform float u_transmission : hint_range(0.0, 1.0) = 0.0;
uniform float u_normal_strength : hint_range(0.0, 2.5) = 0.85;
uniform float u_ao_strength : hint_range(0.0, 2.0) = 0.85;
uniform float u_parallax_depth : hint_range(0.0, 0.04) = 0.012;
uniform float u_micro_detail_strength : hint_range(0.0, 1.0) = 0.18;
uniform float u_macro_weathering : hint_range(0.0, 1.0) = 0.48;
uniform float u_flammable : hint_range(0.0, 1.0) = 0.0;
uniform float u_force_local_triplanar : hint_range(0.0, 1.0) = 0.0;
uniform float u_triplanar_scale : hint_range(0.05, 6.0) = 0.5;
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

vec3 micro_normal_grad(vec3 p) {
	float e = 0.08;
	float c = noise3(p);
	float gx = noise3(p + vec3(e, 0.0, 0.0)) - c;
	float gy = noise3(p + vec3(0.0, e, 0.0)) - c;
	float gz = noise3(p + vec3(0.0, 0.0, e)) - c;
	return vec3(gx, gy, gz);
}

vec3 stress_heatmap(float ratio) {
	float r = clamp(ratio, 0.0, 1.35);
	vec3 col_safe = vec3(0.015, 0.42, 0.13);
	vec3 col_mid = vec3(0.68, 0.52, 0.01);
	vec3 col_amber = vec3(0.90, 0.22, 0.006);
	vec3 col_crit = vec3(0.86, 0.015, 0.02);

	if (r < 0.45) {
		return mix(col_safe, col_mid, r / 0.45);
	} else if (r < 0.78) {
		return mix(col_mid, col_amber, (r - 0.45) / 0.33);
	} else {
		return mix(col_amber, col_crit, clamp((r - 0.78) / 0.24, 0.0, 1.0));
	}
}

vec3 apply_material_tint(vec3 tex_albedo, vec3 tint_rgb, vec3 ref_rgb) {
	// When tint matches the authored photographic plate reference color, preserve 100% of
	// natural multi-tone photographic variation (mortar vs terracotta, rust vs gunmetal).
	// When edited in F1 Material & Stress Studio, shift smoothly via luminance.
	float shift = clamp(length(tint_rgb - ref_rgb) * 2.4, 0.0, 1.0);
	vec3 rel_tinted = tex_albedo * (tint_rgb / max(ref_rgb, vec3(0.08)));
	float tex_lum = dot(tex_albedo, vec3(0.299, 0.587, 0.114));
	float ref_lum = max(dot(ref_rgb, vec3(0.299, 0.587, 0.114)), 0.08);
	vec3 lum_tinted = tint_rgb * clamp(tex_lum / ref_lum, 0.20, 1.85);
	vec3 result = clamp(mix(rel_tinted, lum_tinted, shift), vec3(0.0), vec3(1.0));

	// Subtle filmic AgX micro-contrast preserving real photographic color fidelity
	float lum = max(dot(result, vec3(0.299, 0.587, 0.114)), 0.001);
	vec3 contrasted = pow(result, vec3(1.06));
	return clamp(mix(vec3(pow(lum, 1.06)), contrasted, 1.05), vec3(0.0), vec3(1.0));
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	// Add u_local_triplanar_offset so COM-recentered fractured chunks stay pixel-locked
	// to their original intact piece's brick courses, wood planks, formwork & rivet seams!
	v_local_pos = VERTEX + u_local_triplanar_offset;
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
		float cut_edge = smoothstep(0.09, 0.0, u_slice_y - v_world_pos.y);
		vec3 cut_base = vec3(0.070, 0.080, 0.098);
		vec3 cut_rim = vec3(0.24, 0.28, 0.34);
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
		float use_local = max(step(0.5, u_local_triplanar), step(0.5, u_force_local_triplanar));
		vec3 tri_pos = mix(v_world_pos, v_local_pos, use_local);
		vec3 tri_nrm = normalize(mix(v_world_normal, v_local_normal, use_local));

		vec3 p = tri_pos * u_triplanar_scale;
		vec3 w = pow(abs(tri_nrm), vec3(u_triplanar_sharpness));
		w /= max(w.x + w.y + w.z, 0.0001);

		float sx = tri_nrm.x >= 0.0 ? 1.0 : -1.0;
		float sz = tri_nrm.z >= 0.0 ? 1.0 : -1.0;

		// Canonical 2.0m-locked UVs (at u_triplanar_scale=0.5: local_x in [-1,+1] -> u in [0,1], local_y in [0,2] -> v in [1,0])
		vec2 uv_x = vec2(-sx * p.z + 0.5, -p.y);
		vec2 uv_y = vec2(p.x + 0.5, p.z + 0.5);
		vec2 uv_z = vec2(sz * p.x + 0.5, -p.y);

		// Sample 2K AO height-cavity map for subtle triplanar micro-parallax depth
		float ao_x0 = texture(u_ao_tex, uv_x).r;
		float ao_y0 = texture(u_ao_tex, uv_y).r;
		float ao_z0 = texture(u_ao_tex, uv_z).r;

		if (u_parallax_depth > 0.0005) {
			vec3 view_world = normalize((INV_VIEW_MATRIX * vec4(VIEW, 0.0)).xyz);
			vec3 view_tri = use_local > 0.5
				? normalize(transpose(mat3(MODEL_MATRIX)) * view_world)
				: view_world;
			float vx_den = max(abs(view_tri.x), 0.35);
			float vy_den = max(abs(view_tri.y), 0.35);
			float vz_den = max(abs(view_tri.z), 0.35);
			uv_x -= vec2(-sx * view_tri.z, -view_tri.y) / vx_den * ((1.0 - ao_x0) * u_parallax_depth);
			uv_y -= vec2(view_tri.x, view_tri.z) / vy_den * ((1.0 - ao_y0) * u_parallax_depth);
			uv_z -= vec2(sz * view_tri.x, -view_tri.y) / vz_den * ((1.0 - ao_z0) * u_parallax_depth);
		}

		// Triplanar 2K Photographic Albedo, Roughness & AO
		vec3 tex_albedo =
			texture(u_albedo_tex, uv_x).rgb * w.x +
			texture(u_albedo_tex, uv_y).rgb * w.y +
			texture(u_albedo_tex, uv_z).rgb * w.z;

		float tex_rough =
			texture(u_roughness_tex, uv_x).r * w.x +
			texture(u_roughness_tex, uv_y).r * w.y +
			texture(u_roughness_tex, uv_z).r * w.z;

		float tex_ao =
			texture(u_ao_tex, uv_x).r * w.x +
			texture(u_ao_tex, uv_y).r * w.y +
			texture(u_ao_tex, uv_z).r * w.z;

		// Triplanar 2K OpenGL Normal Map (Whiteout blend) + close-up micro-detail normal relief
		float wet = clamp(u_wetness, 0.0, 1.0);
		float n_str = u_normal_strength * 1.25 * mix(1.0, 0.50, wet);

		vec3 tx = texture(u_normal_tex, uv_x).xyz * 2.0 - 1.0;
		vec3 ty = texture(u_normal_tex, uv_y).xyz * 2.0 - 1.0;
		vec3 tz = texture(u_normal_tex, uv_z).xyz * 2.0 - 1.0;
		tx.xy *= n_str;
		ty.xy *= n_str;
		tz.xy *= n_str;

		// Texture-Guided Pre-Break Seam Cracks (localized branching ridged failure corridors strictly following u_fracture_mask_tex.r!)
		float crack_drive = max(clamp(u_damage_ratio, 0.0, 1.0), smoothstep(0.68, 1.0, u_stress_ratio));
		float crack_intensity = 0.0;
		float crack_lip = 0.0;
		if (crack_drive > 0.04) {
			float f_x = texture(u_fracture_mask_tex, uv_x).r;
			float f_y = texture(u_fracture_mask_tex, uv_y).r;
			float f_z = texture(u_fracture_mask_tex, uv_z).r;
			float fmask = f_x * w.x + f_y * w.y + f_z * w.z;

			// Multi-scale domain-warped RIDGED 3D structural fault corridors so high damage (0.86)
			// opens realistic branching stair-stepped / jagged failure paths (~25-42% of seams, NEVER 100% uniform black grid!)
			vec3 warp = vec3(
				fbm3(tri_pos * 1.10 + vec3(1.7, 5.2, 3.1)) - 0.5,
				fbm3(tri_pos * 1.10 + vec3(8.3, 2.1, 6.7)) - 0.5,
				fbm3(tri_pos * 1.10 + vec3(4.9, 9.4, 1.3)) - 0.5
			) * 0.72;
			float r1 = 1.0 - abs(fbm3(tri_pos * 0.62 + warp) * 2.0 - 1.0);
			float r2 = 1.0 - abs(fbm3(tri_pos * 1.28 + vec3(9.3, 4.1, 2.7) + warp * 0.55) * 2.0 - 1.0);
			float main_fault = pow(clamp(r1, 0.0, 1.0), 2.8);
			float branch_fault = pow(clamp(r2, 0.0, 1.0), 3.4);
			float corridor = max(main_fault, branch_fault * 0.84);

			// Smoothly widen & lengthen failure corridors as damage increases from 0.05 -> 1.0
			float c_lo = mix(0.84, 0.34, crack_drive);
			float c_hi = c_lo + 0.22;
			float corridor_mask = smoothstep(c_lo, c_hi, corridor);

			float core_crack = smoothstep(0.42 - crack_drive * 0.14, 0.82 - crack_drive * 0.12, fmask) * corridor_mask;
			crack_intensity = clamp(core_crack * smoothstep(0.04, 0.20, crack_drive), 0.0, 1.0);
			// Crisp narrow chipped collar right along the lips of open cracks
			crack_lip = smoothstep(0.14, 0.48, fmask) * (1.0 - crack_intensity) * corridor_mask * smoothstep(0.12, 0.45, crack_drive);

			if (crack_intensity > 0.01) {
				// 3D normal-indented crack lip bevels directly from fracture mask finite differences
				float eps = 0.0024;
				vec2 gx_c = vec2(
					texture(u_fracture_mask_tex, uv_x + vec2(eps, 0.0)).r - f_x,
					texture(u_fracture_mask_tex, uv_x + vec2(0.0, eps)).r - f_x
				);
				vec2 gy_c = vec2(
					texture(u_fracture_mask_tex, uv_y + vec2(eps, 0.0)).r - f_y,
					texture(u_fracture_mask_tex, uv_y + vec2(0.0, eps)).r - f_y
				);
				vec2 gz_c = vec2(
					texture(u_fracture_mask_tex, uv_z + vec2(eps, 0.0)).r - f_z,
					texture(u_fracture_mask_tex, uv_z + vec2(0.0, eps)).r - f_z
				);
				float c_n = crack_intensity * 4.2;
				tx.xy += vec2(gx_c.x, -gx_c.y) * c_n;
				ty.xy += vec2(gy_c.x, -gy_c.y) * c_n;
				tz.xy += vec2(gz_c.x, -gz_c.y) * c_n;
			}
		}

		vec3 n_x = normalize(vec3(tri_nrm.x, tri_nrm.y + tx.y, tri_nrm.z - sx * tx.x));
		vec3 n_y = normalize(vec3(tri_nrm.x + ty.x, tri_nrm.y, tri_nrm.z - ty.y));
		vec3 n_z = normalize(vec3(tri_nrm.x + sz * tz.x, tri_nrm.y + tz.y, tri_nrm.z));

		vec3 blended_n = normalize(n_x * w.x + n_y * w.y + n_z * w.z);

		if (u_micro_detail_strength > 0.005) {
			vec3 mg = micro_normal_grad(tri_pos * 18.0);
			blended_n = normalize(blended_n + mg * (u_micro_detail_strength * mix(1.0, 0.35, wet)));
		}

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

		// World-space macro weathering & vertical rain-streak variation (eliminates any visible tiling!)
		if (u_macro_weathering > 0.005) {
			float macro_n = fbm3(v_world_pos * 0.14 + vec3(2.3, 0.7, 5.1));
			float rain_n = fbm3(vec3(v_world_pos.x * 0.55, v_world_pos.y * 0.09, v_world_pos.z * 0.55));
			float vertical_wall = 1.0 - abs(v_world_normal.y);
			float stain = (macro_n - 0.5) * 0.16 * u_macro_weathering;
			float rain_darken = smoothstep(0.54, 0.84, rain_n) * vertical_wall * 0.14 * u_macro_weathering;
			albedo *= (1.0 + stain - rain_darken);
			albedo *= mix(vec3(0.985, 0.995, 1.012), vec3(1.025, 1.005, 0.970), clamp(macro_n * u_macro_weathering + 0.15, 0.0, 1.0));
			roughness = clamp(roughness + (0.5 - macro_n) * 0.14 * u_macro_weathering + rain_darken * 0.12, 0.04, 1.0);
		}

		// Architectural Studio Ambient Occlusion (2K cavity AO + Y=0 ground contact + edge bevel)
		float baked_ao = pow(clamp(tex_ao, 0.15, 1.0), clamp(u_ao_strength, 0.1, 2.0));
		float ground_contact = mix(0.68, 1.0, smoothstep(0.0, 0.44, max(v_world_pos.y, 0.0)));
		float hemi_ao = mix(0.83, 1.0, smoothstep(-0.35, 0.85, world_n.y));
		float bevel_edge = clamp((1.0 - max(max(abs(v_world_normal.x), abs(v_world_normal.y)), abs(v_world_normal.z))) * 2.1, 0.0, 1.0);
		float combined_ao = clamp(baked_ao * ground_contact * hemi_ao * (1.0 - crack_intensity * 0.78), 0.14, 1.0);
		albedo *= mix(1.0, combined_ao, 0.64);
		albedo = mix(albedo, min(albedo * 1.12 + vec3(0.015), vec3(1.0)), bevel_edge * 0.30);

		// Composite localized texture-guided pre-break cracks + chipped/sheared edge highlights
		if (crack_lip > 0.01) {
			if (metallic >= 0.40) {
				// Bright torn raw-silver metallic specular lip along sheared steel seams
				albedo = mix(albedo, vec3(0.74, 0.77, 0.81), crack_lip * 0.78);
				roughness = mix(roughness, 0.22, crack_lip * 0.85);
				specular = mix(specular, 0.90, crack_lip * 0.80);
			} else {
				// Subtle pale dusty chipped mortar/concrete/splintered wood highlight along open crack lips
				albedo = mix(albedo, min(albedo * 1.24 + vec3(0.045), vec3(0.95)), crack_lip * 0.62);
				roughness = mix(roughness, 0.94, crack_lip * 0.50);
			}
		}
		if (crack_intensity > 0.01) {
			vec3 crack_col = vec3(0.016, 0.015, 0.014);
			albedo = mix(albedo, crack_col, crack_intensity * 0.94);
			roughness = mix(roughness, 0.97, crack_intensity);
			specular = mix(specular, 0.10, crack_intensity);
			metallic *= (1.0 - crack_intensity * 0.85);
		}

		AO = combined_ao;
		AO_LIGHT_AFFECT = 0.62;

		if (u_transmission > 0.01) {
			float ndotv = clamp(abs(dot(NORMAL, VIEW)), 0.0, 1.0);
			float fresnel = pow(1.0 - ndotv, 3.0);
			vec3 deep_glass = mix(albedo, vec3(0.06, 0.20, 0.30), u_transmission * 0.75);
			albedo = mix(deep_glass, vec3(0.68, 0.90, 0.98), fresnel * 0.78);
			specular = mix(specular, 0.95, u_transmission);
			CLEARCOAT = u_transmission * 0.95;
			CLEARCOAT_ROUGHNESS = 0.04;
		}

		// Realistic rising smoke soot streaks (vertically stretched dark carbon soot on masonry/concrete/steel)
		float char_in = clamp(u_char, 0.0, 1.0);
		float is_flammable = step(0.25, u_flammable);
		float soot = clamp(u_soot + (1.0 - is_flammable) * char_in * 0.65, 0.0, 1.0);
		if (soot > 0.005) {
			vec3 plume_p = vec3(tri_pos.x * 1.15, tri_pos.y * 0.32, tri_pos.z * 1.15);
			float soot_plume = fbm3(plume_p + vec3(0.0, -0.45, 0.0));
			float soot_fine = fbm3(tri_pos * 2.8);
			float soot_mask = clamp(soot * (0.48 + soot_plume * 0.72 + (soot_fine - 0.5) * 0.25), 0.0, 1.0);
			albedo = mix(albedo, vec3(0.024, 0.023, 0.022), soot_mask * 0.94);
			roughness = mix(roughness, 0.96, soot_mask * 0.90);
			specular = mix(specular, 0.16, soot_mask * 0.75);
			metallic *= (1.0 - soot_mask * 0.88);
		}

		// Realistic matte jet-black charred timber (NO orange lava polka-dot blotches!)
		if (is_flammable > 0.5 && char_in > 0.005) {
			float grain_var = (fbm3(vec3(tri_pos.x * 2.2, tri_pos.y * 0.65, tri_pos.z * 2.2)) - 0.5) * 0.28;
			float height_bias = fract(v_world_pos.y * 0.5) * 0.24;
			float char_front = char_in * 1.32 - height_bias + grain_var;
			float char_mask = smoothstep(0.08, 0.42, char_front);
			float scorch_halo = smoothstep(-0.08, 0.22, char_front) * (1.0 - char_mask);

			float c1 = fbm3(tri_pos * 9.5 + vec3(3.1, 1.7, 6.4));
			float c2 = fbm3(tri_pos * 19.0 + vec3(8.3, 4.9, 2.1));
			float hairline_vein = (1.0 - smoothstep(0.004, 0.020, abs(c1 - 0.5)))
				* (1.0 - smoothstep(0.010, 0.055, abs(c2 - 0.5)));
			float dark_fissure = 1.0 - smoothstep(0.01, 0.075, abs(c1 - 0.5));

			albedo = mix(albedo, albedo * vec3(0.28, 0.20, 0.14), scorch_halo * 0.85);

			vec3 charcoal_col = vec3(0.024, 0.022, 0.021) * (1.0 - dark_fissure * 0.45);
			albedo = mix(albedo, charcoal_col, char_mask * 0.98);
			roughness = mix(roughness, 0.96, char_mask);
			specular = mix(specular, 0.14, char_mask);
			metallic *= (1.0 - char_mask);

			float narrow_front = exp(-pow((char_front - 0.34) * 9.5, 2.0));
			float active_window = smoothstep(0.08, 0.22, char_in) * (1.0 - smoothstep(0.76, 0.94, char_in));
			float subtle_flicker = 0.82 + 0.18 * sin(u_sim_time * 7.5 + tri_pos.x * 4.0 + tri_pos.y * 5.0);
			float dry_factor = 1.0 - smoothstep(0.04, 0.30, wet);

			float hairline_glow = pow(clamp(hairline_vein, 0.0, 1.0), 1.6) * narrow_front * active_window * subtle_flicker * dry_factor;
			emission += vec3(1.55, 0.28, 0.025) * hairline_glow;
		}

		// Water wetness: darkened porous albedo + glossy wet sheen (roughness -> 0.14)
		if (wet > 0.005) {
			float porous = 1.0 - metallic * 0.65;
			albedo *= mix(1.0, 0.54, wet * porous);
			roughness = mix(roughness, 0.14, wet);
			specular = mix(specular, 0.78, wet);
		}

		// Structural Stress Heatmap Overlay (toggled globally via V -> u_stress_view)
		if (stress_blend > 0.005) {
			float shade_relief = clamp(combined_ao * 0.85 + 0.22, 0.55, 1.05);
			vec3 shaded_stress = stress_col * shade_relief;
			albedo = mix(albedo, shaded_stress, stress_blend * 0.92);
			roughness = mix(roughness, 0.78, stress_blend * 0.85);
			metallic *= (1.0 - stress_blend * 0.92);
			specular = mix(specular, 0.18, stress_blend);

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
