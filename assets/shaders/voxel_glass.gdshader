shader_type spatial;
render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

// Translucent architectural glazing shader for greedy-meshed VoxelMaterial.Glass surfaces.
// Crisp Fresnel sky-blue reflections, subtle glass tint from COLOR.rgb, low roughness (0.06),
// and Fresnel-driven alpha in [0.34 .. 0.72] so building interiors read cleanly through windows.

global uniform float u_slice_y;
global uniform float u_stress_view;
global uniform float u_sim_time;

uniform vec3 u_sky_refl_top : source_color = vec3(0.26, 0.56, 0.92);
uniform vec3 u_sky_refl_horizon : source_color = vec3(0.84, 0.93, 0.99);
uniform float u_reflection_strength : hint_range(0.0, 2.0) = 1.05;

varying vec3 v_world_pos;
varying vec3 v_world_normal;

vec3 srgb_to_linear(vec3 c) {
	vec3 lo = c / 12.92;
	vec3 hi = pow((c + vec3(0.055)) / 1.055, vec3(2.4));
	return mix(lo, hi, step(vec3(0.04045), c));
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}

void fragment() {
	// Horizontal architectural Y-layer CAD slicing
	if (v_world_pos.y > u_slice_y) {
		discard;
	}

	vec3 glass_tint = srgb_to_linear(clamp(COLOR.rgb, vec3(0.0), vec3(1.0)));
	float corner_ao = clamp(COLOR.a, 0.42, 1.0);

	vec3 view_n = normalize(NORMAL);
	vec3 view_v = normalize(VIEW);
	float ndotv = clamp(abs(dot(view_n, view_v)), 0.0, 1.0);
	float fresnel = pow(1.0 - ndotv, 2.6);

	// World-space architectural sky-to-horizon reflection
	vec3 view_world = normalize((INV_VIEW_MATRIX * vec4(view_v, 0.0)).xyz);
	vec3 refl_w = reflect(-view_world, normalize(v_world_normal));
	float sky_t = smoothstep(-0.12, 0.62, refl_w.y);
	float horizon_band = exp(-pow((refl_w.y - 0.06) * 4.5, 2.0));

	vec3 sky_col = mix(u_sky_refl_horizon * 0.78, u_sky_refl_top, sky_t);
	sky_col = mix(sky_col, u_sky_refl_horizon * 1.15, horizon_band * 0.52);

	// Blend subtle interior glass tint with crisp Fresnel sky reflection & mullion-edge AO
	vec3 deep_tint = glass_tint * mix(0.55, 0.85, corner_ao);
	vec3 albedo = mix(deep_tint, sky_col, clamp(fresnel * 0.78 + 0.18, 0.0, 1.0));
	vec3 emission = sky_col * (fresnel * 0.26 * u_reflection_strength);
	float alpha = clamp(mix(0.34, 0.72, fresnel), 0.34, 0.72);

	// Subtle structural stress overlay tint when Stress View (V) is enabled
	float stress_blend = clamp(u_stress_view, 0.0, 1.0);
	if (stress_blend > 0.005) {
		vec3 stress_tint = vec3(0.04, 0.56, 0.36);
		albedo = mix(albedo, stress_tint, stress_blend * 0.55);
		emission += stress_tint * (stress_blend * 0.14);
	}

	ALBEDO = albedo;
	ROUGHNESS = 0.06;
	METALLIC = 0.08;
	SPECULAR = 0.95;
	CLEARCOAT = 0.85;
	CLEARCOAT_ROUGHNESS = 0.04;
	EMISSION = emission;
	ALPHA = alpha;
}
