shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled;

global uniform vec3 u_wind_vec;
global uniform float u_sim_time;
global uniform float u_slice_y;

// Per-puddle instance controls (single shared ShaderMaterial across pooled puddles)
instance uniform float u_life_norm = 1.0;
instance uniform float u_seed = 0.0;
instance uniform float u_wet_suppress = 0.0;

uniform float u_fire_emission : hint_range(0.5, 8.0) = 2.65;
uniform float u_iridescence_strength : hint_range(0.0, 1.5) = 0.34;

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
        p = rot * p * 2.07 + vec2(13.1, 7.9);
        amp *= 0.5;
    }
    return v;
}

// Subtle, muted petroleum thin-film iridescence (dark oil slick with glancing petrol sheen — never neon!)
vec3 thin_film_iridescence(float phase) {
    vec3 a = vec3(0.16, 0.18, 0.21);
    vec3 b = vec3(0.18, 0.16, 0.20);
    vec3 c = vec3(1.0, 1.0, 1.0);
    vec3 d = vec3(0.10, 0.36, 0.64);
    return a + b * cos(6.2831853 * (c * phase + d));
}

// Rich Houdini pyro fire ramp: crimson ember -> vivid orange -> luminous gold
vec3 fuel_fire_ramp(float t) {
    vec3 c0 = vec3(0.32, 0.02, 0.004);
    vec3 c1 = vec3(1.35, 0.17, 0.010);
    vec3 c2 = vec3(2.65, 0.82, 0.05);
    vec3 c3 = vec3(3.85, 3.05, 1.55);

    if (t < 0.35) {
        return mix(c0, c1, t / 0.35);
    } else if (t < 0.72) {
        return mix(c1, c2, (t - 0.35) / 0.37);
    }
    return mix(c2, c3, (t - 0.72) / 0.28);
}

void vertex() {
    v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
    if (v_world_pos.y > u_slice_y + 0.20) {
        discard;
    }

    float life = clamp(u_life_norm, 0.0, 1.0);
    if (life <= 0.002) {
        discard;
    }

    vec2 p = UV * 2.0 - 1.0;
    vec2 seed_off = vec2(u_seed * 27.3, u_seed * 41.7);
    vec2 wind_xz = u_wind_vec.xz;
    float wind_speed = length(wind_xz);
    vec2 wind_dir = wind_speed > 0.05 ? (wind_xz / wind_speed) : vec2(1.0, 0.0);

    // Strong asymmetric spilled-oil lobes so puddles read as organic splattered fuel, never discs
    float ang = atan(p.y, p.x);
    float lobe_warp = 0.13 * sin(ang * 3.0 + u_seed * 19.0) + 0.08 * cos(ang * 5.0 - u_seed * 31.0);
    float noise_warp = (fbm2d(p * 2.6 + seed_off) - 0.5) * 0.44 + (noise2d(p * 5.8 - seed_off) - 0.5) * 0.16;
    float r = length(p) + lobe_warp + noise_warp;

    // Crisp initial splash spot that expands smoothly with physical puddle Radius -> steady slick -> burnout shrink
    float burnout_shrink = mix(0.20, 0.78, smoothstep(0.0, 0.38, life));
    float spawn_t = 1.0 - smoothstep(0.95, 1.0, life);
    float slick_radius = mix(0.58, burnout_shrink, spawn_t);

    float oil_mask = 1.0 - smoothstep(slick_radius - 0.08, slick_radius + 0.04, r);
    // Tight dark soot rim hugging the actual warped puddle contour (no pale outer halo!)
    float scorch_mask = 1.0 - smoothstep(slick_radius + 0.01, slick_radius + 0.16, r);
    float burnout_fade = smoothstep(0.0, 0.14, life);

    float total_alpha = max(oil_mask * 0.94, scorch_mask * 0.36 * smoothstep(0.0, 0.45, life)) * burnout_fade;
    if (total_alpha <= 0.015) {
        discard;
    }

    // Animated swirl & restrained thin-film sheen across dark glossy crude-oil surface
    float t = u_sim_time;
    vec2 swirl_uv = p * 3.2 + seed_off - wind_dir * (t * 0.12);
    float oil_swirl = fbm2d(swirl_uv + vec2(fbm2d(swirl_uv * 1.6 + t * 0.18)));
    float ndotv = clamp(dot(normalize(NORMAL), normalize(VIEW)), 0.0, 1.0);
    float irid_phase = oil_swirl * 1.40 + (1.0 - ndotv) * 1.65 + t * 0.06 + u_seed;
    vec3 irid_col = thin_film_iridescence(irid_phase);

    vec3 oil_base = vec3(0.014, 0.015, 0.018);
    float sheen_factor = oil_mask * (0.14 + 0.65 * pow(1.0 - ndotv, 2.2)) * u_iridescence_strength * smoothstep(0.05, 0.35, life);
    vec3 slick_albedo = mix(vec3(0.028, 0.026, 0.027), oil_base + irid_col * (sheen_factor * 0.30), oil_mask);

    // Jagged flickering combustion waves & broken fiery perimeter ring
    float wind_bias = dot(normalize(p + vec2(0.0001)), wind_dir) * min(0.32, wind_speed * 0.04);
    float ring_coord = r * 13.0 - t * 4.2 + oil_swirl * 4.2 - wind_bias * 4.0;
    float ring_wave = pow(0.5 + 0.5 * sin(ring_coord), 3.8);

    float flicker_noise = fbm2d(p * 7.2 - wind_dir * (t * 2.2) + vec2(t * 1.4, -t * 1.7) + seed_off);
    float fast_flicker = 0.72 + 0.28 * sin(t * 14.5 + oil_swirl * 8.0 + u_seed * 19.0);

    float edge_dist = abs(r - (slick_radius - 0.05));
    float edge_ring = (1.0 - smoothstep(0.015, 0.14, edge_dist)) * smoothstep(0.30, 0.80, flicker_noise) * 1.15;

    float interior_fire = oil_mask * ring_wave * smoothstep(0.42, 0.84, flicker_noise) * 0.62;
    float sputter_gate = mix(smoothstep(0.45, 0.85, flicker_noise), 1.0, smoothstep(0.08, 0.32, life));
    float fire_strength = clamp((edge_ring + interior_fire) * fast_flicker * sputter_gate, 0.0, 1.0);

    float life_fire_power = smoothstep(0.02, 0.22, life) * (1.0 - clamp(u_wet_suppress, 0.0, 0.9) * 0.65);
    fire_strength *= life_fire_power;

    vec3 fire_col = fuel_fire_ramp(fire_strength) * (fire_strength * u_fire_emission);

    ALBEDO = slick_albedo;
    ROUGHNESS = mix(0.90, 0.09, oil_mask * smoothstep(0.05, 0.30, life));
    METALLIC = mix(0.02, 0.22, oil_mask * smoothstep(0.05, 0.30, life));
    SPECULAR = 0.82;
    EMISSION = fire_col;
    ALPHA = clamp(max(total_alpha, fire_strength * 0.90), 0.0, 1.0);
}
