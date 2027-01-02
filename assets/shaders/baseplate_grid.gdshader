shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// Infinite Concrete-to-Hologram Baseplate — Solid Core & Dissolve Frontier Shader (Wave 5)
// Inside the solid core (dist < halfCore - 5m): photorealistic 2K weathered architectural concrete
// (sleek dark matte obsidian concrete in Dark Holodeck, warm stone in Golden Hour, architectural
// museum concrete in Daylight) with ultra-subtle hairline drafting seams — ZERO loud plaid grid.
// Across the dissolve frontier (halfCore - 5m -> halfCore + 6m): individual 2.0m tiles geometrically
// fracture with blazing luminous cyan (#28E0FF) holographic cliff edges into the infinite 520m grid.

global uniform float u_sim_time;

uniform sampler2D u_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_roughness_tex : hint_default_white, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_ao_tex : hint_default_white, filter_linear_mipmap, repeat_enable;

uniform vec4 u_deck_tint : source_color = vec4(0.74, 0.775, 0.815, 1.0);
uniform vec4 u_major_grid_color : source_color = vec4(0.56, 0.60, 0.65, 1.0);
uniform vec4 u_macro_grid_color : source_color = vec4(0.45, 0.50, 0.56, 1.0);
uniform vec4 u_minor_tick_color : source_color = vec4(0.60, 0.64, 0.69, 1.0);
uniform vec4 u_holo_color : source_color = vec4(0.16, 0.88, 1.0, 1.0);

uniform float u_half_size = 32.0;
uniform float u_grid_size = 2.0;
uniform float u_tex_scale : hint_range(0.02, 1.0) = 0.125;
uniform float u_normal_strength : hint_range(0.0, 2.0) = 0.82;
uniform float u_holo_emission_gain : hint_range(0.2, 8.0) = 2.4;
uniform float u_core_grid_glow : hint_range(0.0, 1.0) = 0.0;
uniform float u_core_grid_opacity : hint_range(0.0, 1.0) = 0.34;

// Seismic Earthquake Voxel Ravine cutout (exact 0.125m micro-voxel grid alignment with EarthquakeMath!)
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

float hex_cell_hash(vec2 p) {
	vec2 r = vec2(1.0, 1.7320508);
	vec2 h = r * 0.5;
	vec2 a = mod(p, r) - h;
	vec2 b = mod(p - h, r) - h;
	vec2 gv = dot(a, a) < dot(b, b) ? a : b;
	vec2 id = floor((p - gv) * 2.0 + 0.5);
	return hash21(id);
}

float aa_grid_line(vec2 coord, float thickness_px) {
	vec2 grid = abs(fract(coord - 0.5) - 0.5);
	vec2 fw = max(fwidth(coord), vec2(0.0001));
	vec2 aa = grid / (fw * thickness_px);
	return clamp(1.0 - min(min(aa.x, aa.y), 1.0), 0.0, 1.0);
}

float tile_survival_margin(vec2 tile_id) {
	vec2 tile_center = tile_id * u_grid_size;
	float d_box = max(abs(tile_center.x), abs(tile_center.y));
	float dissolve_t = (d_box - (u_half_size - 4.0)) / 10.0;
	if (dissolve_t <= 0.0) {
		return 1.0;
	}
	if (dissolve_t >= 1.0) {
		return -1.0;
	}
	float sq_h = hash21(tile_id + vec2(17.3, 41.9));
	float hx_h = hex_cell_hash(tile_center * 0.24);
	float thresh = mix(sq_h, hx_h, 0.36) * 0.86 + 0.08;
	return thresh - dissolve_t;
}

float eval_ravine_sdf(vec2 xz) {
	if (u_ravine_active < 0.5 || u_ravine_half_width <= 0.01) {
		return 99.0;
	}
	vec2 vox_xz = (floor(xz * 8.0) + 0.5) * 0.125;
	vec2 d = normalize(u_ravine_dir);
	vec2 perp = vec2(-d.y, d.x);
	vec2 rel = vox_xz - u_ravine_center;
	float along = dot(rel, d);
	float across = dot(rel, perp);
	float norm = abs(along) / max(u_ravine_half_len, 0.1);
	if (norm >= 1.0) {
		return 99.0;
	}
	float taper = norm <= 0.62 ? 1.0 : (1.0 - smoothstep(0.62, 1.0, norm));
	float half_w = floor(u_ravine_half_width * taper * 8.0 + 0.5) * 0.125;
	if (half_w < 0.06) {
		return 99.0;
	}
	float q_along = floor(along * 4.0) * 0.25;
	float zig = floor((sin(q_along * 0.85 + u_ravine_seed) * 0.58 + sin(q_along * 2.15 - u_ravine_seed * 1.7) * 0.26) * 8.0 + 0.5) * 0.125;
	return abs(across - zig) - half_w;
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	vec2 xz = v_world_pos.xz;
	vec2 cell_coord = (xz + vec2(u_grid_size * 0.5)) / u_grid_size;
	vec2 tile_id = floor(cell_coord);
	vec2 tile_uv = fract(cell_coord);

	float margin = tile_survival_margin(tile_id);

	// Sub-tile (1.0m quadrant) geometric fragmentation on tiles right on the dissolve threshold
	float sub_dissolve = 0.0;
	if (margin > 0.0 && margin < 0.22) {
		vec2 sub_id = floor(cell_coord * 2.0);
		float sub_h = hash21(sub_id + vec2(91.7, 13.4));
		if (sub_h > margin / 0.22) {
			sub_dissolve = 1.0;
		}
	}

	float ravine_sdf = eval_ravine_sdf(xz);
	float is_solid = (margin > 0.0 && sub_dissolve < 0.5 && ravine_sdf > 0.0) ? 1.0 : 0.0;
	ALPHA = is_solid;
	ALPHA_SCISSOR_THRESHOLD = 0.5;

	// Detect exposed concrete-to-hologram cliff edges ONLY near the dissolve frontier (saves 4 hex-hashes per interior pixel!)
	float d_box = max(abs(xz.x), abs(xz.y));
	float dist_exposed = 1.0;
	float d_sub_edge = 1.0;
	float partial_tile = 0.0;
	if (d_box > u_half_size - 6.5) {
		float n_px = tile_survival_margin(tile_id + vec2( 1.0,  0.0)) > 0.0 ? 1.0 : 0.0;
		float n_nx = tile_survival_margin(tile_id + vec2(-1.0,  0.0)) > 0.0 ? 1.0 : 0.0;
		float n_pz = tile_survival_margin(tile_id + vec2( 0.0,  1.0)) > 0.0 ? 1.0 : 0.0;
		float n_nz = tile_survival_margin(tile_id + vec2( 0.0, -1.0)) > 0.0 ? 1.0 : 0.0;

		if (n_px < 0.5) dist_exposed = min(dist_exposed, 1.0 - tile_uv.x);
		if (n_nx < 0.5) dist_exposed = min(dist_exposed, tile_uv.x);
		if (n_pz < 0.5) dist_exposed = min(dist_exposed, 1.0 - tile_uv.y);
		if (n_nz < 0.5) dist_exposed = min(dist_exposed, tile_uv.y);

		d_sub_edge = min(min(fract(tile_uv.x * 2.0), 1.0 - fract(tile_uv.x * 2.0)),
		                 min(fract(tile_uv.y * 2.0), 1.0 - fract(tile_uv.y * 2.0)));
		partial_tile = (margin > 0.0 && margin < 0.22) ? 1.0 : 0.0;
	}

	// 2K Photorealistic Weathered Cast Architectural Concrete
	vec2 uv = xz * u_tex_scale;
	vec3 tex_alb = texture(u_albedo_tex, uv).rgb;
	float tex_rgh = texture(u_roughness_tex, uv).r;
	float tex_ao = texture(u_ao_tex, uv).r;
	vec3 tex_nrm = texture(u_normal_tex, uv).xyz * 2.0 - 1.0;

	// Macro stain & mineral color variation (zero visible repetition across 64m/96m studio floor)
	float macro_w = noise2(xz * 0.042 + vec2(3.7, 9.1)) * 0.65 + noise2(xz * 0.105 + vec2(11.3, 4.2)) * 0.35;
	vec3 deck_col = tex_alb * u_deck_tint.rgb * (0.88 + macro_w * 0.22) * mix(0.80, 1.0, tex_ao);

	tex_nrm.xy *= u_normal_strength;
	vec3 world_n = normalize(vec3(tex_nrm.x, 1.0, -tex_nrm.y));
	NORMAL = normalize((VIEW_MATRIX * vec4(world_n, 0.0)).xyz);

	// Ultra-subtle hairline architectural drafting seams inside the solid concrete center
	float major_2m = aa_grid_line(cell_coord, 0.92);
	float macro_8m = aa_grid_line(cell_coord * 0.25, 1.25);

	vec2 cell_local = abs(fract(xz / u_grid_size + 0.5) - 0.5) * u_grid_size;
	float near_center = (1.0 - smoothstep(0.11, 0.15, min(cell_local.x, cell_local.y)))
		* (1.0 - smoothstep(0.20, 0.24, max(cell_local.x, cell_local.y)));
	float minor_1m = aa_grid_line(xz / (u_grid_size * 0.5), 0.85) * near_center;

	deck_col = mix(deck_col, u_minor_tick_color.rgb, minor_1m * 0.26 * u_core_grid_opacity);
	deck_col = mix(deck_col, u_major_grid_color.rgb, major_2m * 0.48 * u_core_grid_opacity);
	deck_col = mix(deck_col, u_macro_grid_color.rgb, macro_8m * 0.72 * u_core_grid_opacity);

	// Clean ground-matched shadow bevel on the concrete lip directly bordering an open seismic ravine
	if (ravine_sdf < 0.32) {
		float lip = 1.0 - smoothstep(0.0, 0.32, ravine_sdf);
		deck_col = mix(deck_col, deck_col * 0.68, lip * 0.55);
	}

	// Concentrate luminous holographic energy cleanly at the perimeter dissolve frontier (halfCore - 5m .. +6m)
	float frontier_zone = smoothstep(u_half_size - 5.2, u_half_size - 0.8, d_box);

	float exposed_core = 1.0 - smoothstep(0.012, 0.068, dist_exposed);
	float exposed_glow = 1.0 - smoothstep(0.0, 0.24, dist_exposed);

	float tile_border = 1.0 - smoothstep(0.010, 0.036, min(min(tile_uv.x, 1.0 - tile_uv.x), min(tile_uv.y, 1.0 - tile_uv.y)));
	float scan_pulse = 0.68 + 0.32 * sin(d_box * 1.15 - u_sim_time * 3.0);
	float pulse_ring = smoothstep(0.93, 1.0, sin(d_box * 0.42 - u_sim_time * 1.55) * 0.5 + 0.5);
	float sub_rim = partial_tile * (1.0 - smoothstep(0.012, 0.055, d_sub_edge)) * 1.25;

	float frontier_energy =
		exposed_core * 2.15
		+ exposed_glow * 0.52
		+ tile_border * frontier_zone * (0.85 * scan_pulse + pulse_ring * 0.65)
		+ sub_rim;

	// Whisper-faint interior hairline circuit glow ONLY in Dark Holodeck (kept strictly independent of frontier gain)
	float core_hairline_glow = (major_2m * 0.28 + macro_8m * 0.78) * u_core_grid_glow;

	// Subtle cool cyan light bounce onto concrete tiles immediately bordering dissolved gaps
	deck_col = mix(deck_col, mix(deck_col, u_holo_color.rgb * 0.55, 0.50), clamp(exposed_glow * 0.62 + frontier_zone * 0.14, 0.0, 0.68));

	vec3 holo_core_col = mix(u_holo_color.rgb, vec3(0.86, 0.98, 1.0), clamp(exposed_core * 0.65, 0.0, 0.75));
	vec3 emission = holo_core_col * (frontier_energy * u_holo_emission_gain)
		+ u_holo_color.rgb * core_hairline_glow;

	float rough = clamp(tex_rgh * 1.06 + (0.5 - macro_w) * 0.14, 0.54, 0.90);
	rough = mix(rough, 0.22, clamp(exposed_glow * 0.65, 0.0, 1.0));

	ALBEDO = deck_col;
	ROUGHNESS = rough;
	METALLIC = mix(0.02, 0.22, clamp(exposed_core, 0.0, 1.0));
	SPECULAR = 0.38;
	AO = clamp(tex_ao, 0.42, 1.0);
	EMISSION = emission;
}
