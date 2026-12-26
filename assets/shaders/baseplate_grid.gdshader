shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// Floating Architectural Baseplate Shader ("Houdini Studio Cast-Concrete Plinth")
// Top face: cool mid-light museum concrete (~#CFD6DE under daylight) with crisp anti-aliased
// 2.0m major grid, 1.0m center drafting ticks, and 8.0m structural bay lines.
// Bevel & vertical slab sides: darkened #363E48 chamfer & deep architectural slate monolith edge.

uniform sampler2D u_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D u_roughness_tex : hint_default_white, filter_linear_mipmap, repeat_enable;

// Calibrated so tex_alb (#DDE0E4) * u_top_tint lands at crisp cool museum concrete (#CFD6DE under studio sun)
uniform vec4 u_top_tint : source_color = vec4(0.76, 0.795, 0.835, 1.0);
uniform vec4 u_bevel_color : source_color = vec4(0.24, 0.275, 0.32, 1.0);
uniform vec4 u_side_color : source_color = vec4(0.145, 0.17, 0.205, 1.0);
uniform vec4 u_bottom_color : source_color = vec4(0.085, 0.10, 0.125, 1.0);

uniform vec4 u_major_grid_color : source_color = vec4(0.51, 0.565, 0.625, 1.0);
uniform vec4 u_minor_tick_color : source_color = vec4(0.57, 0.62, 0.68, 1.0);
uniform vec4 u_macro_grid_color : source_color = vec4(0.39, 0.445, 0.51, 1.0);
uniform vec4 u_border_line_color : source_color = vec4(0.32, 0.37, 0.435, 1.0);

uniform float u_half_size = 32.0;
uniform float u_grid_size = 2.0;
uniform float u_tex_scale : hint_range(0.02, 1.0) = 0.125;
uniform float u_normal_strength : hint_range(0.0, 2.0) = 0.55;

varying vec3 v_world_pos;
varying vec3 v_world_normal;

// Screen-space derivative anti-aliased grid line mask (0..1)
float aa_grid_line(vec2 coord, float thickness_px) {
	vec2 grid = abs(fract(coord - 0.5) - 0.5);
	vec2 fw = max(fwidth(coord), vec2(0.0001));
	vec2 aa = grid / (fw * thickness_px);
	float line = 1.0 - min(min(aa.x, aa.y), 1.0);
	return clamp(line, 0.0, 1.0);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}

void fragment() {
	vec3 wn = normalize(v_world_normal);
	float top_mask = smoothstep(0.86, 0.96, wn.y);
	float bevel_mask = smoothstep(0.25, 0.75, wn.y) * (1.0 - top_mask);
	float bottom_mask = smoothstep(-0.5, -0.85, wn.y);

	// World-space UV sampling so resizing 32m / 64m / 96m never stretches texture
	vec2 top_uv = v_world_pos.xz * u_tex_scale;
	vec2 side_uv = (abs(wn.x) > abs(wn.z))
		? vec2(v_world_pos.z, v_world_pos.y) * (u_tex_scale * 1.6)
		: vec2(v_world_pos.x, v_world_pos.y) * (u_tex_scale * 1.6);
	vec2 sample_uv = mix(side_uv, top_uv, top_mask);

	vec3 tex_alb = texture(u_albedo_tex, sample_uv).rgb;
	float tex_rgh = texture(u_roughness_tex, sample_uv).r;
	vec3 tex_nrm = texture(u_normal_tex, sample_uv).xyz * 2.0 - 1.0;

	// Subtle cast plaster/concrete micro-normal on top face
	if (top_mask > 0.5) {
		tex_nrm.xy *= u_normal_strength;
		vec3 perturbed = normalize(vec3(wn.x + tex_nrm.x, wn.y, wn.z - tex_nrm.y));
		NORMAL = normalize((VIEW_MATRIX * vec4(perturbed, 0.0)).xyz);
	}

	// Enhance subtle cast-concrete tonal micro-variation on the studio deck
	vec3 tex_contrast = clamp((tex_alb - vec3(0.72)) * 1.45 + vec3(0.72), vec3(0.0), vec3(1.0));
	vec3 top_col = tex_contrast * u_top_tint.rgb;

	// Architectural grid aligned to GridPos 2.0m cells:
	// GridPos(0,0,0) spans [-1, +1], so cell borders sit at odd coordinates (coord + 1.0) / 2.0
	vec2 cell_coord = (v_world_pos.xz + vec2(u_grid_size * 0.5)) / u_grid_size;
	float major_2m = aa_grid_line(cell_coord, 1.55);

	// Macro 8.0m architectural structural bay reference lines (every 4 cells)
	vec2 macro_coord = (v_world_pos.xz + vec2(u_grid_size * 0.5)) / (u_grid_size * 4.0);
	float macro_8m = aa_grid_line(macro_coord, 1.95);

	// Minor 1.0m drafting tick crosshairs centered inside each 2.0m cell
	vec2 minor_coord = v_world_pos.xz / (u_grid_size * 0.5);
	vec2 cell_local = abs(fract(v_world_pos.xz / u_grid_size + 0.5) - 0.5) * u_grid_size;
	float near_center = (1.0 - smoothstep(0.16, 0.21, min(cell_local.x, cell_local.y)))
		* (1.0 - smoothstep(0.28, 0.33, max(cell_local.x, cell_local.y)));
	float minor_1m = aa_grid_line(minor_coord, 1.2) * near_center;

	// Crisp perimeter framing border 0.48m inside the chamfer edge + subtle edge AO
	float edge_dist = u_half_size - max(abs(v_world_pos.x), abs(v_world_pos.z));
	float fw_edge = max(fwidth(edge_dist), 0.002);
	float border_line = 1.0 - smoothstep(0.0, fw_edge * 2.4, abs(edge_dist - 0.48));
	float inside_border = smoothstep(0.48, 0.56, edge_dist);
	float outer_margin_tint = 1.0 - smoothstep(0.12, 0.48, edge_dist);

	// Subtle radial studio vignette so center architectural showcase pops cleanly
	float radial = clamp(length(v_world_pos.xz) / max(u_half_size * 1.32, 1.0), 0.0, 1.0);
	top_col *= mix(1.0, 0.90, radial * radial);
	top_col *= mix(1.0, 0.91, outer_margin_tint);

	// Composite architectural grid cleanly onto museum concrete surface
	top_col = mix(top_col, u_minor_tick_color.rgb, minor_1m * 0.62 * inside_border);
	top_col = mix(top_col, u_major_grid_color.rgb, major_2m * 0.72 * inside_border);
	top_col = mix(top_col, u_macro_grid_color.rgb, macro_8m * 0.78 * inside_border);
	top_col = mix(top_col, u_border_line_color.rgb, border_line * 0.85);

	// Darkened architectural chamfer bevel & cast-slate monolith slab skirt + dark soffit
	float side_grad = clamp((v_world_pos.y + 2.0) * 0.5, 0.0, 1.0);
	vec3 side_col = u_side_color.rgb * mix(0.72, 1.05, side_grad) * (0.84 + tex_alb.r * 0.24);
	vec3 bevel_col = u_bevel_color.rgb * (0.86 + tex_alb.r * 0.20);

	vec3 final_col = side_col;
	final_col = mix(final_col, bevel_col, bevel_mask);
	final_col = mix(final_col, top_col, top_mask);
	final_col = mix(final_col, u_bottom_color.rgb, bottom_mask);

	// Satin matte architectural plaster finish so key sun doesn't blow out specular on the deck
	float top_rough = mix(clamp(tex_rgh * 1.08, 0.62, 0.86), 0.68, max(major_2m, macro_8m) * 0.35);
	float side_rough = clamp(0.78 + (tex_rgh - 0.65) * 0.22, 0.64, 0.92);

	ALBEDO = final_col;
	ROUGHNESS = mix(side_rough, top_rough, top_mask);
	METALLIC = mix(0.10, 0.01, top_mask);
	SPECULAR = mix(0.36, 0.34, top_mask);
}
