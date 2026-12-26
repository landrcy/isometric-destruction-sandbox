shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, unshaded;

// Translucent Architectural Fresnel Hologram Shader for Build & Blueprint Ghost Previews
// Supports Cyan (Stable), Amber (NearLimit), Red (WillCollapse), and Blocked states.

global uniform float u_sim_time;

uniform vec4 u_tint_color : source_color = vec4(0.14, 0.78, 0.94, 1.0);
uniform float u_fresnel_power : hint_range(0.5, 6.0) = 2.2;
uniform float u_alpha : hint_range(0.05, 0.95) = 0.34;
uniform float u_scanline_density : hint_range(1.0, 40.0) = 14.0;
uniform float u_scanline_speed : hint_range(0.0, 8.0) = 2.0;
uniform float u_pulse_speed : hint_range(0.0, 10.0) = 2.4;
uniform float u_edge_boost : hint_range(0.5, 4.0) = 1.85;

varying vec3 v_world_pos;

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	// Crisp architectural Fresnel silhouette rim
	float ndotv = clamp(abs(dot(normalize(NORMAL), normalize(VIEW))), 0.0, 1.0);
	float fresnel = pow(1.0 - ndotv, u_fresnel_power);

	// Subtle animated horizontal drafting scanlines sweeping upward
	float wave = sin(v_world_pos.y * u_scanline_density - u_sim_time * u_scanline_speed);
	float scanline = smoothstep(0.25, 0.92, wave * 0.5 + 0.5);

	// Gentle rhythmic pulse (faster in warning/collapse states)
	float pulse = 0.88 + 0.12 * sin(u_sim_time * u_pulse_speed);

	// Bright crisp edge + soft tinted translucent fill
	vec3 rim_color = mix(u_tint_color.rgb, vec3(1.0), 0.38);
	vec3 color = mix(u_tint_color.rgb * 0.92, rim_color * u_edge_boost, fresnel * 0.82);
	color += u_tint_color.rgb * scanline * 0.22;

	float final_alpha = clamp(
		(u_alpha + fresnel * 0.48 + scanline * 0.08) * pulse,
		0.10,
		0.92
	);

	ALBEDO = color;
	ALPHA = final_alpha;
}
