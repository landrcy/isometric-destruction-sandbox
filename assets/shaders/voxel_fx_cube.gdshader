shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, unshaded;

// Ultra-fast Pure Voxel Translucent + Bloom Shader for Fire, Smoke, Steam, Dust & Water Cubes.
// Single GPU-instanced MultiMesh draw call (~15 ALU ops/pixel, zero textures, zero raymarching!):
//   COLOR.rgb         = per-voxel sRGB/linear color tint
//   COLOR.a           = per-voxel transparency [0..1]
//   INSTANCE_CUSTOM.r = HDR bloom emission multiplier (0 = matte smoke/dust, 0.2..0.8 = water sheen, 1.8..4.8 = blazing fire)
//   INSTANCE_CUSTOM.g = subtle face shading contrast [0..1] (default ~0.35)

varying vec4 v_color;
varying float v_bloom;
varying float v_face_shade;

void vertex() {
	v_color = COLOR;
	v_bloom = INSTANCE_CUSTOM.r;
	// Directional cube face shading in world space so translucent voxel blocks stay crisp & readable
	vec3 wn = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	float top_boost = clamp(wn.y * 0.14, -0.16, 0.16);
	float sun_side = clamp(dot(wn, normalize(vec3(0.55, 0.72, 0.42))) * 0.16, -0.12, 0.16);
	v_face_shade = clamp(0.92 + top_boost + sun_side, 0.72, 1.14);
}

void fragment() {
	vec3 base_col = v_color.rgb * v_face_shade;
	ALBEDO = base_col;
	ALPHA = clamp(v_color.a, 0.0, 1.0);
	EMISSION = base_col * max(v_bloom, 0.0);
}
