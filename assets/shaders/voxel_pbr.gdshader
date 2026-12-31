shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// Teardown / Houdini Architectural Render PBR shader for greedy-meshed 0.125m micro-voxels.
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

float fbm3(vec3 p) {
	return noise3(p) * 0.58 + noise3(p * 2.13 + vec3(3.1, 1.7, 5.3)) * 0.28 + noise3(p * 4.41 + vec3(7.9, 4.1, 2.3)) * 0.14;
}

vec3 micro_normal_grad(vec3 p, vec3 scale) {
	float e = 0.12;
	vec3 sp = p * scale;
	float c = noise3(sp);
	float gx = noise3(sp + vec3(e, 0.0, 0.0)) - c;
	float gy = noise3(sp + vec3(0.0, e, 0.0)) - c;
	float gz = noise3(sp + vec3(0.0, 0.0, e)) - c;
	return vec3(gx, gy, gz);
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

	int mat_id = int(round(v_uv2.x * 31.0));
	float stress_ratio = clamp(v_uv2.y, 0.0, 1.0);

	float is_burning = step(0.55, flag_w);
	float is_stressed = step(0.20, flag_w) * (1.0 - step(0.55, flag_w)) + step(0.88, flag_w);

	// 1. Crisp anti-aliased voxel-seam micro-bevel & mortar edge shading (softened on organic foliage & grass)
	vec2 cell_f = fract(UV);
	vec2 edge_d = min(cell_f, 1.0 - cell_f);
	vec2 fw = max(fwidth(UV), vec2(0.001));

	float dist_fade = 1.0 - smoothstep(14.0, 42.0, v_cam_dist);
	float nyquist_fade = clamp(1.0 - max(fw.x, fw.y) * 2.1, 0.0, 1.0);

	float mat_bevel_scale = 1.0;
	if (mat_id == 18) { // LeafFoliage: very soft bevels so canopies read organic & lush
		mat_bevel_scale = 0.24;
	} else if (mat_id == 15) { // GrassTop: gentle organic meadow turf bevels
		mat_bevel_scale = 0.34;
	} else if (mat_id == 16) { // DirtSoil: subtle earthy clod bevels
		mat_bevel_scale = 0.42;
	} else if (mat_id == 17) { // TreeBark: medium vertical bark seams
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

	// 2. Material-specific local-space procedural PBR textures (100% locked to chunk/island local space -> zero swimming!)
	float grain_fade = 1.0 - smoothstep(18.0, 56.0, v_cam_dist);
	vec3 gp = v_local_pos;
	float n_macro = noise3(gp * 2.8 + vec3(1.7, 4.3, 2.9));
	float n_fine = noise3(gp * 24.0 + vec3(7.1, 2.3, 5.4));
	float n_micro = noise3(gp * 56.0 + vec3(11.3, 8.7, 3.1));

	vec3 bump_scale = vec3(22.0);
	float bump_strength = 0.16;

	if (mat_id == 15) {
		// GRASS TOP: Rich sunlit meadow grass blades on top + organic overhanging grassy turf lip on vertical sides!
		vec3 soil_linear = srgb_to_linear(vec3(0.32, 0.22, 0.14));
		if (v_local_normal.y > 0.5) {
			float meadow_patch = fbm3(gp * 0.55 + vec3(4.2, 0.0, 7.8));
			float tuft = noise3(vec3(gp.x * 38.0, gp.y * 8.0, gp.z * 38.0));
			float blades = noise3(vec3(gp.x * 78.0 + tuft * 1.4, gp.y * 12.0, gp.z * 78.0 - tuft * 1.2));
			vec3 lush_green = srgb_to_linear(vec3(0.22, 0.48, 0.14));
			vec3 sun_clover = srgb_to_linear(vec3(0.41, 0.61, 0.19));
			vec3 deep_moss = srgb_to_linear(vec3(0.14, 0.34, 0.11));
			vec3 grass_col = mix(lush_green, sun_clover, smoothstep(0.32, 0.72, meadow_patch));
			grass_col = mix(grass_col, deep_moss, smoothstep(0.62, 0.88, 1.0 - tuft) * 0.48);
			// Fine sunlit blade tip highlights vs base shadow
			grass_col *= (0.86 + blades * 0.30);
			albedo = mix(albedo, grass_col, 0.72);
			roughness = clamp(0.86 + (1.0 - blades) * 0.10, 0.72, 0.98);
			bump_scale = vec3(48.0, 12.0, 48.0);
			bump_strength = 0.24;
		} else if (v_local_normal.y > -0.5) {
			// Vertical side of grass turf voxel: ragged overhanging grass fringe over rich earth!
			float overhang = 0.54 + (noise3(gp * vec3(18.0, 2.0, 18.0)) - 0.5) * 0.38
			                      + (noise3(gp * vec3(42.0, 3.0, 42.0)) - 0.5) * 0.16;
			float lip_mask = smoothstep(overhang - 0.08, overhang + 0.06, cell_f.y);
			float dirt_pebble = smoothstep(0.72, 0.88, n_micro);
			vec3 side_soil = soil_linear * (0.82 + n_fine * 0.34) + vec3(0.035, 0.028, 0.022) * dirt_pebble;
			vec3 lip_grass = albedo * (0.82 + n_fine * 0.32);
			// Darken thin shadow crease directly beneath overhanging grass edge
			float under_lip = smoothstep(overhang - 0.18, overhang - 0.04, cell_f.y) * (1.0 - lip_mask);
			side_soil *= (1.0 - under_lip * 0.34);
			albedo = mix(side_soil, lip_grass, lip_mask);
			roughness = mix(0.95, 0.88, lip_mask);
			bump_scale = vec3(32.0, 24.0, 32.0);
			bump_strength = 0.22;
		} else {
			albedo = soil_linear * (0.82 + n_fine * 0.28);
			roughness = 0.96;
		}
	} else if (mat_id == 16) {
		// DIRT SOIL: Stratified horizontal earth bands + scattered tiny mineral pebbles & root flecks
		float strata = noise3(vec3(gp.x * 2.2, gp.y * 14.0, gp.z * 2.2));
		float clod = fbm3(gp * 9.5 + vec3(3.7, 1.9, 6.4));
		float pebble = smoothstep(0.76, 0.90, noise3(gp * 46.0 + vec3(5.2, 8.1, 2.7)));
		float dark_humus = smoothstep(0.68, 0.88, 1.0 - clod);
		albedo *= mix(0.80, 1.18, strata * 0.55 + clod * 0.45);
		albedo = mix(albedo, albedo * 0.68, dark_humus * 0.45);
		albedo = mix(albedo, srgb_to_linear(vec3(0.58, 0.54, 0.48)), pebble * 0.58);
		roughness = clamp(0.92 + (1.0 - pebble) * 0.06 - pebble * 0.14, 0.72, 0.99);
		bump_scale = vec3(28.0, 36.0, 28.0);
		bump_strength = 0.28;
	} else if (mat_id == 17) {
		// TREE BARK: Deep vertical furrowed bark ridges with warm-brown crests and dark recessed fissures
		float furrow_w = noise3(vec3(gp.x * 26.0, gp.y * 4.2, gp.z * 26.0));
		float furrow_fine = noise3(vec3(gp.x * 54.0, gp.y * 9.5, gp.z * 54.0));
		float bark_ridge = smoothstep(0.24, 0.74, furrow_w * 0.72 + furrow_fine * 0.28);
		// Cut-end wood rings on top/bottom faces (+Y/-Y) when a trunk is chopped!
		if (abs(v_local_normal.y) > 0.5) {
			float ring = sin(length(fract(gp.xz * 1.6) - vec2(0.5)) * 36.0 + n_fine * 2.5) * 0.5 + 0.5;
			vec3 heartwood = srgb_to_linear(vec3(0.62, 0.45, 0.26));
			albedo = mix(heartwood * 0.78, heartwood * 1.12, ring);
			roughness = 0.82;
			bump_scale = vec3(30.0, 12.0, 30.0);
			bump_strength = 0.16;
		} else {
			albedo *= mix(0.56, 1.24, bark_ridge);
			roughness = clamp(0.94 - bark_ridge * 0.10, 0.76, 0.98);
			bump_scale = vec3(36.0, 6.0, 36.0);
			bump_strength = 0.34;
		}
	} else if (mat_id == 18) {
		// LEAF FOLIAGE: Lush multi-tone dappled botanical leaf clusters with bright sunlit tips
		float cluster = fbm3(gp * 4.8 + vec3(2.4, 6.1, 1.9));
		float leaf_dot = noise3(gp * 34.0 + vec3(9.3, 4.7, 3.2));
		float leaf_micro = noise3(gp * 64.0);
		vec3 sun_leaf = srgb_to_linear(vec3(0.32, 0.58, 0.18));
		vec3 deep_leaf = srgb_to_linear(vec3(0.08, 0.23, 0.08));
		vec3 foliage = mix(deep_leaf, sun_leaf, smoothstep(0.22, 0.80, cluster * 0.65 + leaf_dot * 0.35));
		// Sunlit top-crown boost
		foliage *= mix(0.84, 1.18, smoothstep(-0.3, 0.85, v_local_normal.y));
		foliage *= (0.86 + leaf_micro * 0.28);
		albedo = mix(albedo, foliage, 0.74);
		roughness = clamp(0.78 + (1.0 - leaf_dot) * 0.14, 0.66, 0.95);
		bump_scale = vec3(38.0);
		bump_strength = 0.28;
	} else if (mat_id == 19 || mat_id == 12) {
		// MOSSY STONE (19) & CUT STONE (12): Chiseled ashlar masonry blocks + crevices + moss patina
		float course_v = fract(UV.y * 0.5);
		float course_row = floor(UV.y * 0.5);
		float block_u = fract(UV.x * 0.25 + mod(course_row, 2.0) * 0.5);
		float joint = max(
			1.0 - smoothstep(0.0, 0.055 + fw.y * 0.8, min(course_v, 1.0 - course_v)),
			1.0 - smoothstep(0.0, 0.040 + fw.x * 0.8, min(block_u, 1.0 - block_u))
		) * dist_fade * nyquist_fade;
		float stone_tex = fbm3(gp * 8.5 + vec3(1.1, 4.7, 8.3));
		float mineral = smoothstep(0.78, 0.92, n_micro);
		albedo *= mix(0.82, 1.16, stone_tex);
		albedo += vec3(0.025) * mineral;
		albedo *= (1.0 - joint * 0.26);
		if (mat_id == 19) {
			float moss_n = fbm3(gp * 2.6 + vec3(5.3, 1.2, 7.9));
			float moss_top = smoothstep(0.32, 0.72, moss_n + max(v_local_normal.y, 0.0) * 0.36 + joint * 0.22);
			vec3 moss_col = srgb_to_linear(vec3(0.18, 0.39, 0.14)) * (0.85 + n_fine * 0.30);
			albedo = mix(albedo, moss_col, moss_top * 0.68);
			roughness = mix(roughness, 0.94, moss_top * 0.6);
		}
		bump_scale = vec3(24.0);
		bump_strength = 0.26;
	} else if (mat_id == 1) {
		// BRICK: Rich kiln-fired clay grain + crisp running-bond lime mortar courses
		float row_idx = floor(UV.y);
		float b_u = fract(UV.x * 0.5 + mod(row_idx, 2.0) * 0.5);
		float b_v = fract(UV.y);
		float mortar = max(
			1.0 - smoothstep(0.0, 0.085 + fw.y, min(b_v, 1.0 - b_v)),
			1.0 - smoothstep(0.0, 0.055 + fw.x, min(b_u, 1.0 - b_u))
		) * dist_fade * nyquist_fade;
		float clay = (n_fine * 0.6 + n_micro * 0.4 - 0.5) * 2.0;
		albedo *= (1.0 + clay * 0.085);
		vec3 mortar_col = srgb_to_linear(vec3(0.66, 0.63, 0.57));
		albedo = mix(albedo, mortar_col, mortar * 0.58);
		roughness = clamp(roughness + mortar * 0.08 - clay * 0.05, 0.08, 0.98);
		bump_scale = vec3(26.0);
		bump_strength = 0.22;
	} else if (mat_id == 3 || mat_id == 4) {
		// WOOD PLANK & TIMBER BEAM: Warm elongated wood-grain fibers + subtle plank lap lines
		float fiber = noise3(vec3(gp.x * 5.0 + gp.z * 5.0, gp.y * 34.0, gp.z * 26.0 - gp.x * 4.0));
		float ring_streak = sin((gp.y * 28.0 + fiber * 4.2)) * 0.5 + 0.5;
		albedo *= mix(0.88, 1.11, ring_streak * 0.65 + n_fine * 0.35);
		roughness = clamp(roughness + (0.5 - ring_streak) * 0.09, 0.45, 0.96);
		bump_scale = vec3(10.0, 32.0, 10.0);
		bump_strength = 0.18;
	} else if (mat_id == 20) {
		// CRYO ICE: Sparkling crystalline frost facets, internal glacial fracture veins & subtle cyan subsurface glow
		float crystal = fbm3(gp * 10.0 + vec3(3.1, 7.4, 2.2));
		float facet = noise3(gp * 34.0 + vec3(8.2, 1.9, 5.7));
		float vein = 1.0 - smoothstep(0.0, 0.12, abs(crystal - 0.52));
		vec3 deep_ice = srgb_to_linear(vec3(0.36, 0.74, 0.96));
		vec3 frost_white = srgb_to_linear(vec3(0.86, 0.96, 1.00));
		albedo = mix(deep_ice, frost_white, smoothstep(0.28, 0.78, crystal * 0.65 + facet * 0.35));
		albedo = mix(albedo, frost_white, vein * 0.55);
		roughness = clamp(0.10 + (1.0 - facet) * 0.18 + vein * 0.14, 0.06, 0.42);
		metallic = 0.08;
		bump_scale = vec3(36.0);
		bump_strength = 0.20;
	} else if (mat_id == 21 || mat_id == 22 || mat_id == 23) {
		// AUTOMOTIVE CLEARCOAT & STAINLESS TANKER CHROME: Glossy low-roughness metallic micro-flake finish
		float flake = noise3(gp * 68.0 + vec3(2.1, 5.3, 8.7));
		albedo *= (0.95 + flake * 0.10);
		roughness = clamp(roughness - 0.04 + flake * 0.05, 0.10, 0.34);
		bump_scale = vec3(48.0);
		bump_strength = 0.05;
	} else if (mat_id == 24) {
		// RUBBER TIRE: Deep matte vulcanized tread ridges
		float tread = sin((gp.x + gp.y + gp.z) * 52.0) * 0.5 + 0.5;
		albedo *= mix(0.82, 1.12, tread * 0.55 + n_fine * 0.45);
		roughness = clamp(0.90 + (1.0 - tread) * 0.08, 0.80, 0.98);
		bump_scale = vec3(44.0);
		bump_strength = 0.26;
	} else {
		// CONCRETE / STEEL / ASPHALT / SHEET METAL: Crisp architectural micro-grain
		float grain_signed = ((n_fine * 0.55 + n_micro * 0.25 * grain_fade + n_macro * 0.20) - 0.5) * 2.0;
		float grain_amt = u_grain_strength * mix(1.0, 0.55, metallic);
		albedo *= (1.0 + grain_signed * 0.05 * grain_amt);
		roughness = clamp(roughness - grain_signed * 0.06 * grain_amt, 0.04, 1.0);
	}

	// Apply subtle bevel groove & top-left chamfer catch after material texturing
	albedo *= (1.0 - seam_mask * mix(0.14, 0.09, metallic));
	albedo = min(albedo * (1.0 + chamfer_catch * 0.09) + vec3(chamfer_catch * 0.004), vec3(1.0));
	roughness = clamp(roughness + seam_mask * 0.05, 0.04, 1.0);

	// Local-space micro-normal relief for sunlit grass, bark, dirt, stone, brick, concrete & wood
	if (grain_fade > 0.02 && u_grain_strength > 0.01) {
		vec3 mg = micro_normal_grad(gp, bump_scale);
		mg -= v_local_normal * dot(mg, v_local_normal);
		float b_amt = bump_strength * grain_fade * u_grain_strength * (1.0 - metallic * 0.55);
		vec3 local_n = normalize(v_local_normal + mg * b_amt);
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
		float vein_macro = noise3(gp * 4.2 + vec3(0.0, -u_sim_time * 0.22, 0.0));
		float vein_detail = noise3(gp * 11.5 + vec3(2.3, -u_sim_time * 0.35, 1.7));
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

		// Crisp subtle architectural load-contour elevation lines so structure depth reads effortlessly in X-Ray mode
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
