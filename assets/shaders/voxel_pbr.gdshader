shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// Teardown / Houdini Architectural Render PBR shader for greedy-meshed 0.125m micro-voxels.
// Channel contracts matched 1:1 with VoxelGreedyMesher.cs & VoxelMeshBridge.cs:
//   COLOR.rgb  = per-brick/plank/voxel sRGB albedo (converted to linear below)
//   COLOR.a    = baked 4-neighbor corner Ambient Occlusion [0.42..1.0]
//   UV         = voxel-space face coordinates (1.0 unit = 0.125m voxel)
//   CUSTOM0.r  = effective surface roughness [0..1]
//   CUSTOM0.g  = effective surface metallic  [0..1]
//   CUSTOM0.b  = char level normalized       [0..1]
//   CUSTOM0.a  = state flag (0.00=normal, 0.35=stressed, 0.70=burning, 1.00=burning+stressed)

global uniform float u_slice_y;
global uniform float u_stress_view;
global uniform float u_sim_time;

uniform float u_bevel_strength : hint_range(0.0, 1.0) = 0.58;
uniform float u_grain_strength : hint_range(0.0, 1.0) = 1.0;
uniform float u_ao_strength : hint_range(0.0, 1.5) = 0.88;
uniform float u_ember_intensity : hint_range(0.0, 5.0) = 2.6;

varying vec3 v_world_pos;
varying vec3 v_local_pos;
varying vec3 v_world_normal;
varying vec3 v_local_normal;
varying vec4 v_custom0;
varying float v_cam_dist;

vec3 srgb_to_linear(vec3 c) {
	vec3 lo = c / 12.92;
	vec3 hi = pow((c + vec3(0.055)) / 1.055, vec3(2.4));
	return mix(lo, hi, step(vec3(0.04045), c));
}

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

vec3 micro_normal_grad(vec3 p) {
	float e = 0.12;
	float c = noise3(p);
	float gx = noise3(p + vec3(e, 0.0, 0.0)) - c;
	float gy = noise3(p + vec3(0.0, e, 0.0)) - c;
	float gz = noise3(p + vec3(0.0, 0.0, e)) - c;
	return vec3(gx, gy, gz);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_local_pos = VERTEX;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_local_normal = normalize(NORMAL);
	v_custom0 = CUSTOM0;
	v_cam_dist = length((VIEW_MATRIX * vec4(v_world_pos, 1.0)).xyz);
}

void fragment() {
	// Horizontal architectural Y-layer CAD slicing
	if (v_world_pos.y > u_slice_y) {
		discard;
	}

	// Decode per-voxel vertex channels
	vec3 albedo = srgb_to_linear(clamp(COLOR.rgb, vec3(0.0), vec3(1.0)));
	float baked_ao = clamp(COLOR.a, 0.30, 1.0);

	float roughness = clamp(v_custom0.r, 0.04, 1.0);
	float metallic = clamp(v_custom0.g, 0.0, 1.0);
	float char_level = clamp(v_custom0.b, 0.0, 1.0);
	float flag_w = v_custom0.a;

	float is_burning = step(0.55, flag_w);
	float is_stressed = step(0.20, flag_w) * (1.0 - step(0.55, flag_w)) + step(0.88, flag_w);

	// 1. Crisp anti-aliased voxel-seam micro-bevel & mortar edge shading (even across greedy quads!)
	vec2 cell_f = fract(UV);
	vec2 edge_d = min(cell_f, 1.0 - cell_f);
	vec2 fw = max(fwidth(UV), vec2(0.001));

	float dist_fade = 1.0 - smoothstep(14.0, 40.0, v_cam_dist);
	float nyquist_fade = clamp(1.0 - max(fw.x, fw.y) * 2.1, 0.0, 1.0);
	float bevel_vis = dist_fade * nyquist_fade * u_bevel_strength;

	float seam_width = mix(0.068, 0.042, metallic);
	float seam_u = 1.0 - smoothstep(0.0, seam_width + fw.x * 1.15, edge_d.x);
	float seam_v = 1.0 - smoothstep(0.0, seam_width + fw.y * 1.15, edge_d.y);
	float seam_mask = max(seam_u, seam_v) * bevel_vis;

	// Subtle sunlit upper-left bevel chamfer highlight vs recessed groove shadow
	float top_lip = (1.0 - smoothstep(0.04, 0.14 + fw.y, 1.0 - cell_f.y)) * (1.0 - seam_v);
	float left_lip = (1.0 - smoothstep(0.04, 0.14 + fw.x, cell_f.x)) * (1.0 - seam_u);
	float chamfer_catch = max(top_lip, left_lip * 0.65) * bevel_vis * 0.42;

	albedo *= (1.0 - seam_mask * mix(0.14, 0.09, metallic));
	albedo = min(albedo * (1.0 + chamfer_catch * 0.09) + vec3(chamfer_catch * 0.004), vec3(1.0));
	roughness = clamp(roughness + seam_mask * 0.05, 0.04, 1.0);

	// 2. Procedural local-space micro-grain (tactile concrete/brick/wood, zero swimming on dynamic islands!)
	float grain_fade = 1.0 - smoothstep(18.0, 50.0, v_cam_dist);
	vec3 grain_p = v_local_pos;
	float n_macro = noise3(grain_p * 3.8 + vec3(1.7, 4.3, 2.9));
	float n_fine = noise3(grain_p * 26.0 + vec3(7.1, 2.3, 5.4));
	float n_micro = noise3(grain_p * 56.0 + vec3(11.3, 8.7, 3.1));
	float grain_signed = ((n_fine * 0.55 + n_micro * 0.25 * grain_fade + n_macro * 0.20) - 0.5) * 2.0;

	// Perturb albedo +-4% and roughness +-0.06
	float grain_amt = u_grain_strength * mix(1.0, 0.55, metallic);
	albedo *= (1.0 + grain_signed * 0.04 * grain_amt);
	roughness = clamp(roughness - grain_signed * 0.06 * grain_amt, 0.04, 1.0);

	// Subtle local-space micro-normal relief for sunlit masonry/concrete/wood grain
	if (grain_fade > 0.02 && grain_amt > 0.01) {
		vec3 mg = micro_normal_grad(grain_p * 22.0);
		// Project gradient onto surface tangent plane so flat voxel faces stay crisp
		mg -= v_local_normal * dot(mg, v_local_normal);
		float bump_str = 0.16 * grain_fade * grain_amt * (1.0 - metallic * 0.55);
		vec3 local_n = normalize(v_local_normal + mg * bump_str);
		vec3 world_n = normalize((MODEL_MATRIX * vec4(local_n, 0.0)).xyz);
		NORMAL = normalize((VIEW_MATRIX * vec4(world_n, 0.0)).xyz);
	}

	// 3. Baked corner AO + ground-contact AO + hemisphere relief
	float ground_contact = mix(0.84, 1.0, smoothstep(0.0, 0.34, max(v_world_pos.y, 0.0)));
	float hemi_ao = mix(0.90, 1.0, smoothstep(-0.35, 0.85, v_world_normal.y));
	float combined_ao = clamp(baked_ao * ground_contact * hemi_ao, 0.24, 1.0);

	albedo *= mix(1.0, baked_ao, 0.68 * clamp(u_ao_strength, 0.0, 1.5));
	AO = combined_ao;
	AO_LIGHT_AFFECT = 0.58;

	// 4. Realistic thermal charring & subtle organic charcoal ember veins (volumetric 3D flames provide the bright fire!)
	float specular = mix(0.46, 0.62, metallic);
	vec3 emission = vec3(0.0);

	if (char_level > 0.01) {
		float fissure = 1.0 - smoothstep(0.02, 0.14, abs(n_fine - 0.5));
		// Smoothly darken scorched wood into rich matte charcoal while preserving wood grain & corner AO
		float char_dark = mix(1.0, 0.14, smoothstep(0.05, 0.86, char_level));
		albedo *= char_dark * (1.0 - char_level * fissure * 0.35);
		roughness = mix(roughness, 0.96, char_level * 0.92);
		metallic *= (1.0 - char_level * 0.90);
		specular = mix(specular, 0.14, char_level * 0.85);
	}

	if (is_burning > 0.5 || char_level > 0.65) {
		// Organic world-scale charcoal fissure veins (NEVER uniform 0.125m grid checkerboard!)
		float vein_macro = noise3(grain_p * 4.2 + vec3(0.0, -u_sim_time * 0.22, 0.0));
		float vein_detail = noise3(grain_p * 11.5 + vec3(2.3, -u_sim_time * 0.35, 1.7));
		float hot_patch = smoothstep(0.56, 0.84, vein_macro) * smoothstep(0.46, 0.80, vein_detail);

		float wave_a = sin(u_sim_time * 6.2 + grain_p.x * 2.8 + grain_p.y * 3.4 + grain_p.z * 2.5);
		float wave_b = cos(u_sim_time * 11.3 + grain_p.z * 4.6 - grain_p.x * 2.9);
		float flicker = 0.72 + 0.28 * (0.65 * wave_a + 0.35 * wave_b);

		if (is_burning > 0.5) {
			// Scorch & blacken burning wood cleanly so crisp dark charcoal contrasts against roaring 3D volumetric flames
			float burn_scorch = mix(0.42, 0.16, smoothstep(0.0, 0.65, char_level));
			albedo *= burn_scorch;
			roughness = max(roughness, 0.92);
			// Restrained deep-crimson to warm-amber ember glow strictly inside sparse organic charcoal cracks
			float ember_amt = hot_patch * smoothstep(0.08, 0.55, char_level + 0.22);
			float core_t = smoothstep(0.45, 0.92, ember_amt * flicker);
			vec3 ember_col = mix(vec3(0.75, 0.08, 0.005), vec3(1.85, 0.42, 0.03), core_t);
			emission += ember_col * ember_amt * flicker * (0.28 * u_ember_intensity);
		} else {
			// Faint dying coal trace along deeply charred fissures
			float smolder = smoothstep(0.65, 0.96, char_level) * hot_patch;
			emission += vec3(0.60, 0.06, 0.004) * smolder * flicker * (0.14 * u_ember_intensity);
		}
	}

	// 5. Optional Stress View Heatmap Overlay (toggled globally via V -> u_stress_view)
	float stress_blend = clamp(u_stress_view, 0.0, 1.0);
	if (stress_blend > 0.005) {
		vec3 col_safe = vec3(0.018, 0.44, 0.15);
		float crit_pulse = 0.55 + 0.45 * sin(u_sim_time * 8.5 + v_world_pos.y * 2.2);
		vec3 col_stressed = mix(vec3(0.92, 0.24, 0.01), vec3(0.96, 0.025, 0.02), crit_pulse);
		vec3 stress_col = mix(col_safe, col_stressed, is_stressed);

		float relief = clamp(combined_ao * 0.85 + 0.20, 0.50, 1.05) * (1.0 - seam_mask * 0.18);
		albedo = mix(albedo, stress_col * relief, stress_blend * 0.90);
		roughness = mix(roughness, 0.76, stress_blend * 0.85);
		metallic *= (1.0 - stress_blend * 0.92);
		specular = mix(specular, 0.20, stress_blend);
		emission += stress_col * stress_blend * mix(0.10, 0.68 * crit_pulse + 0.22, is_stressed);
	}

	ALBEDO = albedo;
	ROUGHNESS = roughness;
	METALLIC = metallic;
	SPECULAR = specular;
	EMISSION = emission;
}
