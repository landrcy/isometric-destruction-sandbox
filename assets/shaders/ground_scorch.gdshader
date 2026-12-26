shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled;

global uniform float u_sim_time;
global uniform float u_slice_y;

// Per-scorch instance parameters (shared single ShaderMaterial across pooled blast scorches)
instance uniform float u_seed = 0.0;
instance uniform float u_spawn_time = 0.0;
instance uniform float u_intensity = 1.0;

varying vec3 v_world_pos;

vec2 hash22(vec2 p) {
    p = vec2(dot(p, vec2(127.1, 311.7)), dot(p, vec2(269.5, 183.3)));
    return -1.0 + 2.0 * fract(sin(p) * 43758.5453123);
}

float noise2d(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);

    float a = dot(hash22(i + vec2(0.0, 0.0)), f - vec2(0.0, 0.0));
    float b = dot(hash22(i + vec2(1.0, 0.0)), f - vec2(1.0, 0.0));
    float c = dot(hash22(i + vec2(0.0, 1.0)), f - vec2(0.0, 1.0));
    float d = dot(hash22(i + vec2(1.0, 1.0)), f - vec2(1.0, 1.0));

    return mix(mix(a, b, u.x), mix(c, d, u.x), u.y) * 0.5 + 0.5;
}

float fbm2d(vec2 p) {
    float v = 0.0;
    float amp = 0.55;
    mat2 rot = mat2(vec2(0.8, 0.6), vec2(-0.6, 0.8));
    for (int i = 0; i < 4; i++) {
        v += amp * noise2d(p);
        p = rot * p * 2.11 + vec2(9.7, 14.3);
        amp *= 0.5;
    }
    return v;
}

void vertex() {
    v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
    if (v_world_pos.y > u_slice_y + 0.15) {
        discard;
    }

    // Hide cleanly if Time Rewind scrubs earlier than blast detonation time
    float age_sec = u_sim_time - u_spawn_time;
    if (age_sec < -0.02) {
        discard;
    }

    vec2 p = UV * 2.0 - 1.0;
    float r = length(p);
    if (r >= 1.0) {
        discard;
    }

    float ang = atan(p.y, p.x);
    vec2 seed_off = vec2(u_seed * 37.1, u_seed * 53.7);

    // High-frequency radial blast streaks shooting outward from explosion epicenter
    vec2 polar_coord = vec2(cos(ang) * 3.8 + sin(ang) * 1.4, sin(ang) * 3.8 - cos(ang) * 1.4);
    float ray_streaks = fbm2d(polar_coord * 2.4 + seed_off);
    float fine_grit = fbm2d(p * 7.5 - seed_off);

    float warped_r = r - (ray_streaks - 0.45) * 0.42 - (fine_grit - 0.5) * 0.16;

    // Deep blackened carbonized core + elongated radial soot tendrils
    float core_char = 1.0 - smoothstep(0.08, 0.54, warped_r);
    float outer_soot = (1.0 - smoothstep(0.28, 0.94, warped_r)) * (0.45 + 0.55 * ray_streaks);
    float mask = clamp(max(core_char * 0.95, outer_soot * 0.72) * clamp(u_intensity, 0.2, 1.4), 0.0, 0.94);

    // Smooth quick appear on detonation
    mask *= smoothstep(-0.02, 0.12, age_sec);
    if (mask <= 0.015) {
        discard;
    }

    // Matte charred soot carbon core -> warm brownish-charcoal ash tendrils
    vec3 core_col = vec3(0.018, 0.019, 0.022);
    vec3 soot_col = vec3(0.075, 0.068, 0.064);
    vec3 albedo = mix(soot_col, core_col, core_char);

    // Cooling incandescent ember veins inside the blast crater for the first ~7.5 seconds
    float heat_fade = 1.0 - smoothstep(0.4, 7.5, max(0.0, age_sec));
    float cracks = pow(smoothstep(0.56, 0.86, fine_grit), 2.2) * (1.0 - smoothstep(0.05, 0.42, r));
    float ember_pulse = 0.75 + 0.25 * sin(u_sim_time * 6.5 + fine_grit * 12.0 + u_seed * 19.0);
    vec3 ember_emit = vec3(3.4, 0.68, 0.06) * (cracks * heat_fade * ember_pulse * 1.35);

    ALBEDO = albedo;
    ROUGHNESS = 0.94;
    METALLIC = 0.02;
    SPECULAR = 0.12;
    EMISSION = ember_emit;
    ALPHA = mask;
}
