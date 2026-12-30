shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled;

global uniform vec3 u_wind_vec;
global uniform float u_sim_time;
global uniform float u_slice_y;

// Per-puddle instance controls (single shared ShaderMaterial across pooled puddles)
instance uniform float u_life_norm = 1.0;
instance uniform float u_seed = 0.0;
instance uniform float u_wet_suppress = 0.0;
instance uniform float u_fill_norm = 1.0;   // Smooth 60 FPS liquid spread frontier (0..1) on fixed world quad!
instance uniform float u_wall_drip = 0.0;   // 1.0 = vertical wall drip streak (+UV.y points downward), 0.0 = floor/roof slick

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

// Subtle, muted petroleum thin-film iridescence (dark glossy oil slick with glancing petrol sheen)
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

    // Quad is kept at full target world size so p stays world-locked while u_fill_norm flows smoothly outward!
    vec2 p = UV * 2.0 - 1.0;
    vec2 seed_off = vec2(u_seed * 27.3, u_seed * 41.7);
    float fill = clamp(u_fill_norm, 0.08, 1.0);
    float wall_mode = clamp(u_wall_drip, 0.0, 1.0);

    vec2 wind_xz = u_wind_vec.xz;
    float wind_speed = length(wind_xz);
    vec2 wind_dir = wind_speed > 0.05 ? (wind_xz / wind_speed) : vec2(1.0, 0.0);

    // Shape distance field: organic spreading puddle on floors/roofs, running downward drip fingers on vertical walls
    float r;
    if (wall_mode > 0.5) {
        // Vertical wall splash: impact splash near upper-middle (p.y ~ -0.18), dripping downward along +p.y!
        vec2 wp = p;
        wp.y += 0.18;
        float down_mask = smoothstep(-0.08, 0.45, wp.y);
        float drip_fingers = fbm2d(vec2(wp.x * 5.4 + seed_off.x, wp.y * 1.35 + seed_off.y)) - 0.5;
        float x_scale = mix(1.08, 1.48, down_mask);
        float y_scale = wp.y > 0.0 ? mix(1.05, 0.68, fill) : 1.55;
        r = length(vec2(wp.x * x_scale, wp.y * y_scale)) + drip_fingers * (0.28 + 0.24 * down_mask);
    } else {
        float ang = atan(p.y, p.x);
        float lobe_warp = 0.11 * sin(ang * 3.0 + u_seed * 19.0) + 0.07 * cos(ang * 5.0 - u_seed * 31.0);
        // World-locked stationary organic liquid crevices so expanding frontier flows over fixed ground features!
        float noise_warp = (fbm2d(p * 2.8 + seed_off) - 0.5) * 0.36 + (noise2d(p * 6.2 - seed_off) - 0.5) * 0.14;
        r = length(p) + (lobe_warp + noise_warp) * (0.45 + 0.55 * fill);
    }

    // Smooth continuous liquid spread (driven by 60 FPS u_fill_norm) + gentle burnout shrink
    float burnout_shrink = mix(0.22, 0.80, smoothstep(0.0, 0.36, life));
    float slick_radius = fill * burnout_shrink;

    float edge_soft = mix(0.055, 0.085, fill);
    float oil_mask = 1.0 - smoothstep(slick_radius - edge_soft, slick_radius + 0.035, r);
    float scorch_mask = 1.0 - smoothstep(slick_radius + 0.01, slick_radius + 0.14, r);
    float burnout_fade = smoothstep(0.0, 0.14, life);

    float total_alpha = max(oil_mask * 0.94, scorch_mask * 0.34 * smoothstep(0.0, 0.45, life)) * burnout_fade;
    if (total_alpha <= 0.015) {
        discard;
    }

    // Smooth glossy oil surface with subtle gravity flow on walls or gentle shimmer on floors (zero jitter!)
    float t = u_sim_time;
    vec2 flow_drift = wall_mode > 0.5 ? vec2(0.0, -t * 0.18) : (-wind_dir * (t * 0.06));
    vec2 swirl_uv = p * 3.1 + seed_off + flow_drift;
    float oil_swirl = fbm2d(swirl_uv);
    float ndotv = clamp(dot(normalize(NORMAL), normalize(VIEW)), 0.0, 1.0);
    float irid_phase = oil_swirl * 1.25 + (1.0 - ndotv) * 1.55 + t * 0.04 + u_seed;
    vec3 irid_col = thin_film_iridescence(irid_phase);

    vec3 oil_base = vec3(0.015, 0.014, 0.016);
    float sheen_factor = oil_mask * (0.16 + 0.68 * pow(1.0 - ndotv, 2.1)) * u_iridescence_strength * smoothstep(0.05, 0.35, life);
    vec3 slick_albedo = mix(vec3(0.028, 0.025, 0.026), oil_base + irid_col * (sheen_factor * 0.32), oil_mask);

    // Smooth living combustion waves hugging the spreading liquid rim & interior
    float wind_bias = dot(normalize(p + vec2(0.0001)), wind_dir) * min(0.28, wind_speed * 0.035);
    float ring_coord = r * 10.5 - t * 2.8 + oil_swirl * 3.4 - wind_bias * 3.0;
    float ring_wave = pow(0.5 + 0.5 * sin(ring_coord), 3.0);

    float flicker_noise = fbm2d(p * 5.8 - wind_dir * (t * 1.1) + vec2(t * 0.65, -t * 0.85) + seed_off);
    float gentle_flicker = 0.82 + 0.18 * sin(t * 7.5 + oil_swirl * 5.5 + u_seed * 19.0);

    float edge_dist = abs(r - (slick_radius - 0.04));
    float edge_ring = (1.0 - smoothstep(0.015, 0.13, edge_dist)) * smoothstep(0.26, 0.78, flicker_noise) * 1.15;

    float interior_fire = oil_mask * ring_wave * smoothstep(0.38, 0.82, flicker_noise) * 0.60;
    float sputter_gate = mix(smoothstep(0.45, 0.85, flicker_noise), 1.0, smoothstep(0.08, 0.32, life));
    float fire_strength = clamp((edge_ring + interior_fire) * gentle_flicker * sputter_gate, 0.0, 1.0);

    float life_fire_power = smoothstep(0.02, 0.22, life) * (1.0 - clamp(u_wet_suppress, 0.0, 0.9) * 0.65);
    fire_strength *= life_fire_power;

    vec3 fire_col = fuel_fire_ramp(fire_strength) * (fire_strength * u_fire_emission);

    ALBEDO = slick_albedo;
    ROUGHNESS = mix(0.88, 0.07, oil_mask * smoothstep(0.05, 0.30, life));
    METALLIC = mix(0.02, 0.24, oil_mask * smoothstep(0.05, 0.30, life));
    SPECULAR = 0.88;
    EMISSION = fire_col;
    ALPHA = clamp(max(total_alpha, fire_strength * 0.90), 0.0, 1.0);
}
