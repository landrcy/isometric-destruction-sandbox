shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// Fast Architectural PBR shader for greedy-meshed 0.125m micro-voxels.
// Channel contracts matched 1:1 with VoxelGreedyMesher.cs & VoxelMeshBridge.cs:
//   COLOR.rgb  = per-brick/plank/voxel sRGB albedo (converted to linear below)
//   COLOR.a    = baked 4-neighbor corner Ambient Occlusion [0.42..1.0]
//   UV         = voxel-space face coordinates (1.0 unit = 0.125m voxel)
//   UV2.x      = exact VoxelMaterial ID / 31.0 (for tailored per-material procedural PBR textures)
//   UV2.y      = continuous normalized structural stress loadRatio [0.0..1.0]
//   CUSTOM0.r  = effective surface roughness [0..1]
//   CUSTOM0.g  = effective surface metallic  [0..1]
//   CUSTOM0.b  = char level normalized       [0..1]
//   CUSTOM0.a  = state flag (0.00=normal, 0.35=stressed, 0.70=burning, 1.00=burning+stressed)
//
// Performance-optimized: uses fast face-projected 2D noise (~6x fewer ALU ops than 3D fbm3 +
// 4-tap finite-difference 3D normal gradients) and zero-cost dFdx/dFdy micro-bump relief.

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
varying vec2 v_uv2;
varying float v_cam_dist;

vec3 srgb_to_linear(vec3 c) {
	// Fast accurate sRGB -> linear approximation (avoids per-pixel branching)
	return c * (c * (c * 0.305306011 + 0.682171111) + 0.012522878);
}

float hash21(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * 0.1031);
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.x + p3.y) * p3.z);
}

float noise2(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

// Fast 2-octave 2D FBM (8 hash21 calls vs 24 hash31 calls in 3D fbm3)
float fbm2(vec2 p) {
	return noise2(p) * 0.65 + noise2(p * 2.17 + vec2(4.1, 2.7)) * 0.35;
}

// Axis-aligned face projection in chunk/island local space (100% locked -> zero swimming!)
vec2 face_local_coords(vec3 lp, vec3 ln) {
	vec3 an = abs(ln);
	if (an.y >= an.x && an.y >= an.z) {
		return lp.xz + vec2(lp.y * 0.37, -lp.y * 0.29);
	} else if (an.x >= an.z) {
		return lp.zy + vec2(lp.x * 0.31, -lp.x * 0.23);
	}
	return lp.xy + vec2(lp.z * 0.27, -lp.z * 0.33);
}

// 5-stop vivid engineering stress heatmap (Blue Safe -> Emerald -> Gold -> Orange -> Pulsing Crimson)
vec3 eval_stress_heatmap(float r, float pulse) {
	vec3 c_blue    = vec3(0.025, 0.20, 0.78);  // 0.00: minimal / unloaded
	vec3 c_emerald = vec3(0.020, 0.52, 0.26);  // 0.25: nominal safe structural load
	vec3 c_gold    = vec3(0.92,  0.64, 0.025); // 0.52: elevated load-bearing member
	vec3 c_orange  = vec3(0.96,  0.22, 0.015); // 0.76: high stress / warning
	vec3 c_crimson = mix(vec3(0.96, 0.06, 0.02), vec3(1.0, 0.015, 0.03), pulse); // 0.90+: critical weak-point

	vec3 col = mix(c_blue, c_emerald, smoothstep(0.04, 0.26, r));
	col = mix(col, c_gold, smoothstep(0.26, 0.52, r));
	col = mix(col, c_orange, smoothstep(0.52, 0.76, r));
	col = mix(col, c_crimson, smoothstep(0.76, 0.92, r));
	return col;
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_local_pos = VERTEX;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_local_normal = normalize(NORMAL);
	v_custom0 = CUSTOM0;
	v_uv2 = UV2;
	v_cam_dist = length((VIEW_MATRIX * vec4(v_world_pos, 1.0)).xyz);
}

void fragment() {
	// Default shader omits `discard` to preserve full GPU Hardware Early-Z / Hi-Z rejection on rubble piles & buildings.
	// When CAD Y-slicing is enabled (PageUp/PageDown), VoxelMeshBridge hot-swaps voxel_pbr_sliced.gdshader.

	// Decode per-voxel vertex channels
	vec3 albedo = srgb_to_linear(clamp(COLOR.rgb, vec3(0.0), vec3(1.0)));
	float baked_ao = clamp(COLOR.a, 0.30, 1.0);

	float roughness = clamp(v_custom0.r, 0.04, 1.0);
	float metallic = clamp(v_custom0.g, 0.0, 1.0);
	float char_level = clamp(v_custom0.b, 0.0, 1.0);
	float flag_w = v_custom0.a;

	int mat_id = int(round(v_uv2.x * 31.0));
	float stress_ratio = clamp(v_uv2.y, 0.0, 1.0);

	float is_burning = step(0.55, flag_w);
	float is_stressed = step(0.20, flag_w) * (1.0 - step(0.55, flag_w)) + step(0.88, flag_w);

	// 1. Crisp anti-aliased voxel-seam micro-bevel & mortar edge shading (softened on organic foliage & grass)
	vec2 cell_f = fract(UV);
	vec2 edge_d = min(cell_f, 1.0 - cell_f);
	vec2 fw = max(fwidth(UV), vec2(0.001));

	float dist_fade = 1.0 - smoothstep(10.0, 28.0, v_cam_dist);
	float nyquist_fade = clamp(1.0 - max(fw.x, fw.y) * 2.1, 0.0, 1.0);

	float mat_bevel_scale = 1.0;
	if (mat_id == 18) { // LeafFoliage
		mat_bevel_scale = 0.24;
	} else if (mat_id == 15) { // GrassTop
		mat_bevel_scale = 0.34;
	} else if (mat_id == 16) { // DirtSoil
		mat_bevel_scale = 0.42;
	} else if (mat_id == 17) { // TreeBark
		mat_bevel_scale = 0.52;
	}

	float bevel_vis = dist_fade * nyquist_fade * u_bevel_strength * mat_bevel_scale;

	float seam_width = mix(0.068, 0.042, metallic);
	float seam_u = 1.0 - smoothstep(0.0, seam_width + fw.x * 1.15, edge_d.x);
	float seam_v = 1.0 - smoothstep(0.0, seam_width + fw.y * 1.15, edge_d.y);
	float seam_mask = max(seam_u, seam_v) * bevel_vis;

	float top_lip = (1.0 - smoothstep(0.04, 0.14 + fw.y, 1.0 - cell_f.y)) * (1.0 - seam_v);
	float left_lip = (1.0 - smoothstep(0.04, 0.14 + fw.x, cell_f.x)) * (1.0 - seam_u);
	float chamfer_catch = max(top_lip, left_lip * 0.65) * bevel_vis * 0.42;

	// 2. Fast local-space 2D procedural PBR textures (2 noise2 samples base instead of 3+ noise3 + 4-tap gradient!)
	float grain_fade = 1.0 - smoothstep(10.0, 28.0, v_cam_dist);
	vec3 gp = v_local_pos;
	vec2 fp = face_local_coords(gp, v_local_normal);
	float n_macro = noise2(fp * 2.8 + vec2(1.7, 4.3));
	float n_fine = grain_fade > 0.01 ? noise2(fp * 22.0 + vec2(7.1, 2.3)) : 0.5;
	float height_h = n_fine;
	float bump_amt = 0.0;

	if (mat_id == 15) {
		// GRASS TOP: Rich sunlit meadow grass blades on top + organic overhanging grassy turf lip on vertical sides
		vec3 soil_linear = srgb_to_linear(vec3(0.32, 0.22, 0.14));
		if (v_local_normal.y > 0.5) {
			float meadow_patch = fbm2(gp.xz * 0.55 + vec2(4.2, 7.8));
			float blades = grain_fade > 0.01 ? noise2(gp.xz * 56.0 + vec2(n_fine * 1.2, -n_fine)) : 0.5;
			vec3 lush_green = srgb_to_linear(vec3(0.22, 0.48, 0.14));
			vec3 sun_clover = srgb_to_linear(vec3(0.41, 0.61, 0.19));
			vec3 deep_moss = srgb_to_linear(vec3(0.14, 0.34, 0.11));
			vec3 grass_col = mix(lush_green, sun_clover, smoothstep(0.32, 0.72, meadow_patch));
			grass_col = mix(grass_col, deep_moss, smoothstep(0.62, 0.88, 1.0 - n_fine) * 0.48);
			grass_col *= (0.86 + blades * 0.30);
			albedo = mix(albedo, grass_col, 0.72);
			roughness = clamp(0.86 + (1.0 - blades) * 0.10, 0.72, 0.98);
			height_h = blades;
			bump_amt = 0.22;
		} else if (v_local_normal.y > -0.5) {
			float overhang = 0.54 + (noise2(vec2((gp.x + gp.z) * 16.0, gp.y * 2.0)) - 0.5) * 0.42;
			float lip_mask = smoothstep(overhang - 0.08, overhang + 0.06, cell_f.y);
			float dirt_pebble = smoothstep(0.72, 0.88, n_fine);
			vec3 side_soil = soil_linear * (0.82 + n_fine * 0.34) + vec3(0.035, 0.028, 0.022) * dirt_pebble;
			vec3 lip_grass = albedo * (0.82 + n_fine * 0.32);
			float under_lip = smoothstep(overhang - 0.18, overhang - 0.04, cell_f.y) * (1.0 - lip_mask);
			side_soil *= (1.0 - under_lip * 0.34);
			albedo = mix(side_soil, lip_grass, lip_mask);
			roughness = mix(0.95, 0.88, lip_mask);
			height_h = n_fine;
			bump_amt = 0.18;
		} else {
			albedo = soil_linear * (0.82 + n_fine * 0.28);
			roughness = 0.96;
		}
	} else if (mat_id == 16) {
		// DIRT SOIL: Stratified horizontal earth bands + mineral pebbles
		float strata = noise2(vec2(fp.x * 2.4, gp.y * 14.0));
		float clod = n_macro * 0.55 + n_fine * 0.45;
		float pebble = smoothstep(0.78, 0.91, n_fine);
		float dark_humus = smoothstep(0.68, 0.88, 1.0 - clod);
		albedo *= mix(0.80, 1.18, strata * 0.55 + clod * 0.45);
		albedo = mix(albedo, albedo * 0.68, dark_humus * 0.45);
		albedo = mix(albedo, srgb_to_linear(vec3(0.58, 0.54, 0.48)), pebble * 0.58);
		roughness = clamp(0.92 + (1.0 - pebble) * 0.06 - pebble * 0.14, 0.72, 0.99);
		height_h = clod;
		bump_amt = 0.24;
	} else if (mat_id == 17) {
		// TREE BARK: Vertical furrowed bark ridges + heartwood end-grain rings on cut tops
		if (abs(v_local_normal.y) > 0.5) {
			float ring = sin(length(fract(gp.xz * 1.6) - vec2(0.5)) * 36.0 + n_fine * 2.5) * 0.5 + 0.5;
			vec3 heartwood = srgb_to_linear(vec3(0.62, 0.45, 0.26));
			albedo = mix(heartwood * 0.78, heartwood * 1.12, ring);
			roughness = 0.82;
			height_h = ring;
			bump_amt = 0.14;
		} else {
			float furrow = noise2(vec2(fp.x * 28.0, gp.y * 4.5));
			float bark_ridge = smoothstep(0.24, 0.74, furrow * 0.72 + n_fine * 0.28);
			albedo *= mix(0.56, 1.24, bark_ridge);
			roughness = clamp(0.94 - bark_ridge * 0.10, 0.76, 0.98);
			height_h = bark_ridge;
			bump_amt = 0.30;
		}
	} else if (mat_id == 18) {
		// LEAF FOLIAGE: Lush multi-tone dappled botanical leaf clusters
		float cluster = n_macro * 0.65 + n_fine * 0.35;
		vec3 sun_leaf = srgb_to_linear(vec3(0.32, 0.58, 0.18));
		vec3 deep_leaf = srgb_to_linear(vec3(0.08, 0.23, 0.08));
		vec3 foliage = mix(deep_leaf, sun_leaf, smoothstep(0.22, 0.80, cluster));
		foliage *= mix(0.84, 1.18, smoothstep(-0.3, 0.85, v_local_normal.y));
		foliage *= (0.88 + n_fine * 0.24);
		albedo = mix(albedo, foliage, 0.74);
		roughness = clamp(0.78 + (1.0 - n_fine) * 0.14, 0.66, 0.95);
		height_h = cluster;
		bump_amt = 0.22;
	} else if (mat_id == 19 || mat_id == 12) {
		// MOSSY STONE (19) & CUT STONE (12): Chiseled ashlar masonry blocks + moss patina
		float course_v = fract(UV.y * 0.5);
		float course_row = floor(UV.y * 0.5);
		float block_u = fract(UV.x * 0.25 + mod(course_row, 2.0) * 0.5);
		float joint = max(
			1.0 - smoothstep(0.0, 0.055 + fw.y * 0.8, min(course_v, 1.0 - course_v)),
			1.0 - smoothstep(0.0, 0.040 + fw.x * 0.8, min(block_u, 1.0 - block_u))
		) * dist_fade * nyquist_fade;
		float stone_tex = n_macro * 0.60 + n_fine * 0.40;
		float mineral = smoothstep(0.78, 0.92, n_fine);
		albedo *= mix(0.82, 1.16, stone_tex);
		albedo += vec3(0.025) * mineral;
		albedo *= (1.0 - joint * 0.26);
		if (mat_id == 19) {
			float moss_top = smoothstep(0.34, 0.72, n_macro + max(v_local_normal.y, 0.0) * 0.36 + joint * 0.22);
			vec3 moss_col = srgb_to_linear(vec3(0.18, 0.39, 0.14)) * (0.85 + n_fine * 0.30);
			albedo = mix(albedo, moss_col, moss_top * 0.68);
			roughness = mix(roughness, 0.94, moss_top * 0.6);
		}
		height_h = stone_tex - joint * 0.35;
		bump_amt = 0.24;
	} else if (mat_id == 1) {
		// BRICK: Rich kiln-fired clay grain + crisp running-bond lime mortar courses
		float row_idx = floor(UV.y);
		float b_u = fract(UV.x * 0.5 + mod(row_idx, 2.0) * 0.5);
		float b_v = fract(UV.y);
		float mortar = max(
			1.0 - smoothstep(0.0, 0.085 + fw.y, min(b_v, 1.0 - b_v)),
			1.0 - smoothstep(0.0, 0.055 + fw.x, min(b_u, 1.0 - b_u))
		) * dist_fade * nyquist_fade;
		float clay = (n_fine * 0.65 + n_macro * 0.35 - 0.5) * 2.0;
		albedo *= (1.0 + clay * 0.085);
		vec3 mortar_col = srgb_to_linear(vec3(0.66, 0.63, 0.57));
		albedo = mix(albedo, mortar_col, mortar * 0.58);
		roughness = clamp(roughness + mortar * 0.08 - clay * 0.05, 0.08, 0.98);
		height_h = n_fine - mortar * 0.40;
		bump_amt = 0.20;
	} else if (mat_id == 3 || mat_id == 4) {
		// WOOD PLANK & TIMBER BEAM: Warm elongated wood-grain fibers
		float fiber = noise2(vec2(fp.x * 6.0, fp.y * 28.0));
		float ring_streak = sin((gp.y * 28.0 + fiber * 4.2)) * 0.5 + 0.5;
		albedo *= mix(0.88, 1.11, ring_streak * 0.65 + n_fine * 0.35);
		roughness = clamp(roughness + (0.5 - ring_streak) * 0.09, 0.45, 0.96);
		height_h = ring_streak;
		bump_amt = 0.16;
	} else if (mat_id == 20) {
		// CRYO ICE: Sparkling crystalline frost facets & glacial fracture veins
		float crystal = fbm2(fp * 10.0 + vec2(3.1, 7.4));
		float vein = 1.0 - smoothstep(0.0, 0.12, abs(crystal - 0.52));
		vec3 deep_ice = srgb_to_linear(vec3(0.36, 0.74, 0.96));
		vec3 frost_white = srgb_to_linear(vec3(0.86, 0.96, 1.00));
		albedo = mix(deep_ice, frost_white, smoothstep(0.28, 0.78, crystal * 0.65 + n_fine * 0.35));
		albedo = mix(albedo, frost_white, vein * 0.55);
		roughness = clamp(0.10 + (1.0 - n_fine) * 0.18 + vein * 0.14, 0.06, 0.42);
		metallic = 0.08;
		height_h = crystal;
		bump_amt = 0.16;
	} else if (mat_id == 21 || mat_id == 22 || mat_id == 23) {
		// AUTOMOTIVE CLEARCOAT & STAINLESS TANKER CHROME: Glossy low-roughness metallic finish
		albedo *= (0.96 + n_fine * 0.08);
		roughness = clamp(roughness - 0.04 + n_fine * 0.04, 0.10, 0.34);
		bump_amt = 0.0;
	} else if (mat_id == 24) {
		// RUBBER TIRE: Deep matte vulcanized tread ridges
		float tread = sin((gp.x + gp.y + gp.z) * 52.0) * 0.5 + 0.5;
		albedo *= mix(0.82, 1.12, tread * 0.55 + n_fine * 0.45);
		roughness = clamp(0.90 + (1.0 - tread) * 0.08, 0.80, 0.98);
		height_h = tread;
		bump_amt = 0.22;
	} else {
		// CONCRETE / STEEL / ASPHALT / SHEET METAL: Crisp architectural micro-grain
		float grain_signed = ((n_fine * 0.68 + n_macro * 0.32) - 0.5) * 2.0;
		float grain_amt = u_grain_strength * mix(1.0, 0.55, metallic);
		albedo *= (1.0 + grain_signed * 0.05 * grain_amt);
		roughness = clamp(roughness - grain_signed * 0.06 * grain_amt, 0.04, 1.0);
		height_h = n_fine;
		bump_amt = 0.12;
	}

	// Apply subtle bevel groove & top-left chamfer catch after material texturing
	albedo *= (1.0 - seam_mask * mix(0.14, 0.09, metallic));
	albedo = min(albedo * (1.0 + chamfer_catch * 0.09) + vec3(chamfer_catch * 0.004), vec3(1.0));
	roughness = clamp(roughness + seam_mask * 0.05, 0.04, 1.0);

	// Zero-extra-noise screen-space micro-bump relief via hardware dFdx/dFdy!
	float eff_bump = bump_amt * grain_fade * u_grain_strength * (1.0 - metallic * 0.55);
	if (eff_bump > 0.005) {
		float dhx = dFdx(height_h);
		float dhy = dFdy(height_h);
		vec3 view_n = normalize(NORMAL - vec3(dhx, -dhy, 0.0) * (eff_bump * 1.35));
		NORMAL = view_n;
	}

	// 3. Baked corner AO + ground-contact AO + hemisphere relief
	float ground_contact = mix(0.84, 1.0, smoothstep(0.0, 0.34, max(v_world_pos.y, 0.0)));
	float hemi_ao = mix(0.90, 1.0, smoothstep(-0.35, 0.85, v_world_normal.y));
	float combined_ao = clamp(baked_ao * ground_contact * hemi_ao, 0.24, 1.0);

	albedo *= mix(1.0, baked_ao, 0.68 * clamp(u_ao_strength, 0.0, 1.5));
	AO = combined_ao;
	AO_LIGHT_AFFECT = 0.58;

	// 4. Realistic thermal charring & subtle organic charcoal ember veins
	float specular = mix(0.46, 0.62, metallic);
	vec3 emission = vec3(0.0);

	if (char_level > 0.01) {
		float fissure = 1.0 - smoothstep(0.02, 0.14, abs(n_fine - 0.5));
		float char_dark = mix(1.0, 0.14, smoothstep(0.05, 0.86, char_level));
		albedo *= char_dark * (1.0 - char_level * fissure * 0.35);
		roughness = mix(roughness, 0.96, char_level * 0.92);
		metallic *= (1.0 - char_level * 0.90);
		specular = mix(specular, 0.14, char_level * 0.85);
	}

	if (is_burning > 0.5 || char_level > 0.65) {
		float vein_macro = noise2(fp * 4.2 + vec2(0.0, -u_sim_time * 0.22));
		float vein_detail = noise2(fp * 11.5 + vec2(2.3, -u_sim_time * 0.35));
		float hot_patch = smoothstep(0.56, 0.84, vein_macro) * smoothstep(0.46, 0.80, vein_detail);

		float wave_a = sin(u_sim_time * 6.2 + gp.x * 2.8 + gp.y * 3.4 + gp.z * 2.5);
		float wave_b = cos(u_sim_time * 11.3 + gp.z * 4.6 - gp.x * 2.9);
		float flicker = 0.72 + 0.28 * (0.65 * wave_a + 0.35 * wave_b);

		if (is_burning > 0.5) {
			float burn_scorch = mix(0.42, 0.16, smoothstep(0.0, 0.65, char_level));
			albedo *= burn_scorch;
			roughness = max(roughness, 0.92);
			float ember_amt = hot_patch * smoothstep(0.08, 0.55, char_level + 0.22);
			float core_t = smoothstep(0.45, 0.92, ember_amt * flicker);
			vec3 ember_col = mix(vec3(0.75, 0.08, 0.005), vec3(1.85, 0.42, 0.03), core_t);
			emission += ember_col * ember_amt * flicker * (0.28 * u_ember_intensity);
		} else {
			float smolder = smoothstep(0.65, 0.96, char_level) * hot_patch;
			emission += vec3(0.60, 0.06, 0.004) * smolder * flicker * (0.14 * u_ember_intensity);
		}
	}

	// 5. Continuous Engineering Structural Stress & Weak-Point X-Ray View (toggled via V or HUD Stress button)
	float stress_blend = clamp(u_stress_view, 0.0, 1.0);
	if (stress_blend > 0.005) {
		float effective_stress = max(stress_ratio, is_stressed * 0.90);
		float crit_pulse = 0.52 + 0.48 * sin(u_sim_time * 9.0 + v_world_pos.y * 2.6);
		vec3 stress_col = eval_stress_heatmap(effective_stress, crit_pulse);

		float contour = 1.0 - smoothstep(0.0, 0.075, abs(fract(v_world_pos.y * 2.0) - 0.5));
		float relief = clamp(combined_ao * 0.85 + 0.22, 0.48, 1.08) * (1.0 - seam_mask * 0.16);
		vec3 xray_surface = stress_col * relief * (1.0 + contour * 0.14);

		albedo = mix(albedo, xray_surface, stress_blend * 0.92);
		roughness = mix(roughness, 0.72, stress_blend * 0.85);
		metallic *= (1.0 - stress_blend * 0.92);
		specular = mix(specular, 0.22, stress_blend);

		float high_zone = smoothstep(0.55, 0.92, effective_stress);
		float emit_gain = mix(0.11, 0.26 + 0.62 * crit_pulse, high_zone);
		emission += stress_col * stress_blend * emit_gain;
	}

	ALBEDO = albedo;
	ROUGHNESS = roughness;
	METALLIC = metallic;
	SPECULAR = specular;
	EMISSION = emission;
}
