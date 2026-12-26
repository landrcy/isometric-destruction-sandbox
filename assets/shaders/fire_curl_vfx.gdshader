shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled, unshaded, shadows_disabled;

// Global simulation uniforms synced by SandboxServices & ElementalFireEngine
global uniform vec3 u_wind_vec;
global uniform float u_sim_time;
global uniform float u_slice_y;

// Scene depth buffer for soft-particle edge feathering (orthographic + perspective safe)
uniform sampler2D depth_texture : hint_depth_texture, repeat_disable, filter_nearest;

// Tunable elemental uniforms (updated live from F1 Customizer Drawer)
uniform bool u_use_sim_time_lifecycle = true;
uniform float u_turbulence : hint_range(0.0, 4.0) = 1.25;
uniform float u_smoke_density : hint_range(0.0, 2.5) = 0.85;
uniform float u_steam_density : hint_range(0.0, 2.5) = 0.90;
uniform float u_flame_emission : hint_range(0.5, 6.0) = 2.8;
uniform float u_soft_particle_range : hint_range(0.05, 3.0) = 0.55;
uniform vec3 u_sun_dir = vec3(0.49, 0.79, 0.37);

varying float v_age;
varying float v_type;
varying float v_intensity;
varying float v_seed;
varying float v_alpha_gate;
varying vec3 v_world_pos;

// --- 3D Simplex Noise (Ashima / Gustavson) ---
vec4 permute(vec4 x) {
    return mod(((x * 34.0) + 1.0) * x, 289.0);
}

vec4 taylor_inv_sqrt(vec4 r) {
    return 1.79284291400159 - 0.85373472095314 * r;
}

float snoise3d(vec3 v) {
    const vec2 C = vec2(1.0 / 6.0, 1.0 / 3.0);
    const vec4 D = vec4(0.0, 0.5, 1.0, 2.0);

    vec3 i = floor(v + dot(v, C.yyy));
    vec3 x0 = v - i + dot(i, C.xxx);

    vec3 g = step(x0.yzx, x0.xyz);
    vec3 l = 1.0 - g;
    vec3 i1 = min(g.xyz, l.zxy);
    vec3 i2 = max(g.xyz, l.zxy);

    vec3 x1 = x0 - i1 + C.xxx;
    vec3 x2 = x0 - i2 + C.yyy;
    vec3 x3 = x0 - D.yyy;

    i = mod(i, 289.0);
    vec4 p = permute(permute(permute(
        i.z + vec4(0.0, i1.z, i2.z, 1.0))
        + i.y + vec4(0.0, i1.y, i2.y, 1.0))
        + i.x + vec4(0.0, i1.x, i2.x, 1.0));

    float n_ = 1.0 / 7.0;
    vec3 ns = n_ * D.wyz - D.xzx;

    vec4 j = p - 49.0 * floor(p * ns.z * ns.z);

    vec4 x_ = floor(j * ns.z);
    vec4 y_ = floor(j - 7.0 * x_);

    vec4 x = x_ * ns.x + ns.yyyy;
    vec4 y = y_ * ns.x + ns.yyyy;
    vec4 h = 1.0 - abs(x) - abs(y);

    vec4 b0 = vec4(x.xy, y.xy);
    vec4 b1 = vec4(x.zw, y.zw);

    vec4 s0 = floor(b0) * 2.0 + 1.0;
    vec4 s1 = floor(b1) * 2.0 + 1.0;
    vec4 sh = -step(h, vec4(0.0));

    vec4 a0 = b0.xzyw + s0.xzyw * sh.xxyy;
    vec4 a1 = b1.xzyw + s1.xzyw * sh.zzww;

    vec3 p0 = vec3(a0.xy, h.x);
    vec3 p1 = vec3(a0.zw, h.y);
    vec3 p2 = vec3(a1.xy, h.z);
    vec3 p3 = vec3(a1.zw, h.w);

    vec4 norm = taylor_inv_sqrt(vec4(dot(p0, p0), dot(p1, p1), dot(p2, p2), dot(p3, p3)));
    p0 *= norm.x;
    p1 *= norm.y;
    p2 *= norm.z;
    p3 *= norm.w;

    vec4 m = max(0.6 - vec4(dot(x0, x0), dot(x1, x1), dot(x2, x2), dot(x3, x3)), 0.0);
    m = m * m;
    return 42.0 * dot(m * m, vec4(dot(p0, x0), dot(p1, x1), dot(p2, x2), dot(p3, x3)));
}

// Divergence-free 3D Simplex Curl Noise field for realistic pyro/smoke/steam eddies
vec3 curl_noise_3d(vec3 p) {
    const float e = 0.08;
    const vec3 dx = vec3(e, 0.0, 0.0);
    const vec3 dy = vec3(0.0, e, 0.0);
    const vec3 dz = vec3(0.0, 0.0, e);

    const vec3 o1 = vec3(31.41, 17.23, 47.89);
    const vec3 o2 = vec3(11.73, 59.17, 23.61);

    float p0_y1 = snoise3d(p + dy);
    float p0_y0 = snoise3d(p - dy);
    float p0_z1 = snoise3d(p + dz);
    float p0_z0 = snoise3d(p - dz);

    float p1_x1 = snoise3d(p + o1 + dx);
    float p1_x0 = snoise3d(p + o1 - dx);
    float p1_z1 = snoise3d(p + o1 + dz);
    float p1_z0 = snoise3d(p + o1 - dz);

    float p2_x1 = snoise3d(p + o2 + dx);
    float p2_x0 = snoise3d(p + o2 - dx);
    float p2_y1 = snoise3d(p + o2 + dy);
    float p2_y0 = snoise3d(p + o2 - dy);

    float inv2e = 0.5 / e;
    return vec3(
        (p2_y1 - p2_y0) - (p1_z1 - p1_z0),
        (p0_z1 - p0_z0) - (p2_x1 - p2_x0),
        (p1_x1 - p1_x0) - (p0_y1 - p0_y0)
    ) * inv2e;
}

float fbm3d(vec3 p) {
    float n = snoise3d(p) * 0.65;
    n += snoise3d(p * 2.13 + vec3(13.7, 7.1, 19.3)) * 0.35;
    return n * 0.5 + 0.5;
}

// High-contrast Houdini pyro blackbody ramp tuned for studio daylight readability:
// deep crimson edge -> rich fiery orange -> luminous amber-gold -> concentrated white-yellow core
vec3 blackbody_flame(float t) {
    vec3 c0 = vec3(0.24, 0.015, 0.005); // dark charred ember edge
    vec3 c1 = vec3(1.10, 0.11, 0.012);  // rich crimson
    vec3 c2 = vec3(2.45, 0.56, 0.045);  // deep vivid orange
    vec3 c3 = vec3(3.55, 1.95, 0.32);   // hot amber-gold
    vec3 c4 = vec3(4.80, 4.35, 3.10);   // concentrated incandescent core

    if (t < 0.28) {
        return mix(c0, c1, t / 0.28);
    } else if (t < 0.58) {
        return mix(c1, c2, (t - 0.28) / 0.30);
    } else if (t < 0.84) {
        return mix(c2, c3, (t - 0.58) / 0.26);
    }
    return mix(c3, c4, (t - 0.84) / 0.16);
}

void vertex() {
    // COLOR.r mode encoding:
    //   0.00 (<0.20)  : Tapered Wispy Flame
    //   0.33 (0.20..0.45): Glowing Orange-Gold Ember Spark
    //   0.66 (0.45..0.80): Tall Wind-Bent Billowing Dark Smoke
    //   1.00 (>=0.80) : Dense Bright-White Rising Steam Tower
    float p_type = COLOR.r;
    float p_intensity = mix(0.35, 1.85, COLOR.g);
    float p_seed = COLOR.b;
    float p_wind_drag = COLOR.a;

    float age_sec = 0.0;
    float age_norm = 0.0;
    float buoyancy = 1.5;
    float base_size = 1.0;

    if (u_use_sim_time_lifecycle) {
        float spawn_time = INSTANCE_CUSTOM.x;
        float lifetime = max(0.05, INSTANCE_CUSTOM.y);
        buoyancy = INSTANCE_CUSTOM.z;
        base_size = max(0.04, INSTANCE_CUSTOM.w);
        age_sec = u_sim_time - spawn_time;
        age_norm = age_sec / lifetime;
    } else {
        age_norm = clamp(INSTANCE_CUSTOM.y, 0.0, 1.0);
        age_sec = age_norm * 1.5;
        buoyancy = 2.0;
        base_size = max(0.04, length(MODEL_MATRIX[0].xyz));
    }

    v_age = clamp(age_norm, 0.0, 1.0);
    v_type = p_type;
    v_intensity = p_intensity;
    v_seed = p_seed;

    // Cull pre-spawned (rewound) or expired GPU particles cleanly with zero fillrate
    if (age_norm <= 0.0001 || age_norm >= 0.9999) {
        v_alpha_gate = 0.0;
        v_world_pos = vec3(0.0);
        VERTEX = vec3(0.0);
        MODELVIEW_MATRIX = mat4(0.0);
    } else {
        v_alpha_gate = 1.0;
        vec3 spawn_pos = MODEL_MATRIX[3].xyz;

        float ang = p_seed * 6.2831853;
        float elev = fract(p_seed * 13.37) * 2.0 - 1.0;
        vec3 rand_dir = vec3(cos(ang), elev * 0.35, sin(ang));

        float is_flame = step(p_type, 0.20);
        float is_ember = step(0.20, p_type) * (1.0 - step(0.45, p_type));
        float is_smoke = step(0.45, p_type) * (1.0 - step(0.80, p_type));
        float is_steam = step(0.80, p_type);

        // Buoyancy rise + progressive wind-bent advection (vertical column base curving smoothly downwind!)
        float rise_curve = is_flame * (0.90 + 0.45 * age_norm)
                         + is_ember * (1.15 - 0.30 * age_norm)
                         + is_smoke * (1.05 - 0.18 * age_norm)
                         + is_steam * (1.18 - 0.32 * age_norm);
        float rise = buoyancy * age_sec * rise_curve;

        float wind_bend = is_flame * (0.28 + 0.85 * age_norm)
                        + is_ember * (0.45 + 1.15 * age_norm)
                        + is_smoke * (0.30 + 1.20 * pow(age_norm, 1.20))
                        + is_steam * (0.22 + 0.88 * pow(age_norm, 1.15));
        vec3 wind_offset = u_wind_vec * (age_sec * p_wind_drag * wind_bend);

        float radial_spread = (is_flame * 0.12 + is_ember * 0.85 + is_smoke * 0.42 + is_steam * 0.78) * age_sec;
        vec3 advected = spawn_pos + vec3(0.0, rise, 0.0) + wind_offset + rand_dir * radial_spread;

        // 3D Simplex Curl-Noise eddy turbulence in world space
        float curl_freq = is_flame * 0.58 + is_ember * 0.72 + is_smoke * 0.26 + is_steam * 0.34;
        vec3 curl_sample = advected * curl_freq - u_wind_vec * (u_sim_time * 0.09) + vec3(0.0, -u_sim_time * 0.50, p_seed * 9.0);
        vec3 curl_vel = curl_noise_3d(curl_sample);
        float curl_amp = (is_flame * 0.38 + is_ember * 1.45 + is_smoke * 1.15 + is_steam * 0.72) * u_turbulence;
        vec3 world_center = advected + curl_vel * (curl_amp * smoothstep(0.0, 0.50, age_norm));

        // Particle billboard aspect & size evolution
        float scale_x = base_size;
        float scale_y = base_size;
        if (is_flame > 0.5) {
            float sz = mix(0.62, 1.15, smoothstep(0.0, 0.22, age_norm)) * mix(1.0, 0.36, smoothstep(0.42, 1.0, age_norm));
            scale_x = base_size * sz * 0.82;
            scale_y = base_size * sz * 2.05; // tall slender licking flame tongues!
        } else if (is_ember > 0.5) {
            float sz = mix(1.0, 0.30, smoothstep(0.35, 1.0, age_norm));
            scale_x = base_size * sz * 0.65;
            scale_y = base_size * sz * 2.40; // velocity-aligned incandescent ember streaks!
        } else if (is_smoke > 0.5) {
            float sz = mix(0.70, 2.95, pow(age_norm, 0.68));
            scale_x = base_size * sz;
            scale_y = base_size * sz * 1.06;
        } else {
            float sz = mix(0.75, 2.85, pow(age_norm, 0.62));
            scale_x = base_size * sz;
            scale_y = base_size * sz * 1.10;
        }

        // Orientation: align flames & ember streaks along local buoyancy + wind flow vector; swirl smoke & steam
        float spin = 0.0;
        if (is_flame > 0.5 || is_ember > 0.5) {
            float wind_tilt = is_ember > 0.5 ? 1.05 : 0.78;
            vec3 flow_world = normalize(vec3(0.0, max(1.0, buoyancy), 0.0) + u_wind_vec * (p_wind_drag * wind_tilt) + curl_vel * 0.35);
            vec3 flow_view = (VIEW_MATRIX * vec4(flow_world, 0.0)).xyz;
            spin = atan(-flow_view.x, max(0.001, flow_view.y)) + (p_seed - 0.5) * (is_ember > 0.5 ? 0.16 : 0.26);
        } else {
            float spin_dir = p_seed > 0.5 ? 1.0 : -1.0;
            spin = p_seed * 6.2831853 + spin_dir * age_sec * (0.42 + 0.32 * u_turbulence);
        }

        float cs = cos(spin);
        float sn = sin(spin);
        VERTEX.xy = vec2(VERTEX.x * cs - VERTEX.y * sn, VERTEX.x * sn + VERTEX.y * cs);

        vec3 cam_r = INV_VIEW_MATRIX[0].xyz;
        vec3 cam_u = INV_VIEW_MATRIX[1].xyz;
        vec3 cam_f = INV_VIEW_MATRIX[2].xyz;
        v_world_pos = world_center + cam_r * (VERTEX.x * scale_x) + cam_u * (VERTEX.y * scale_y);

        MODELVIEW_MATRIX = VIEW_MATRIX * mat4(
            vec4(cam_r * scale_x, 0.0),
            vec4(cam_u * scale_y, 0.0),
            vec4(cam_f * scale_x, 0.0),
            vec4(world_center, 1.0)
        );
    }
}

void fragment() {
    if (v_alpha_gate <= 0.001) {
        discard;
    }

    // Honor horizontal Y-layer building slice cleanly
    float slice_fade = 1.0 - smoothstep(u_slice_y + 0.35, u_slice_y + 1.35, v_world_pos.y);
    if (slice_fade <= 0.005) {
        discard;
    }

    vec2 p = UV * 2.0 - 1.0;
    float r2 = dot(p, p);
    if (r2 >= 1.0) {
        discard;
    }

    // Soft-particle intersection feathering against opaque scene geometry
    float raw_depth = texture(depth_texture, SCREEN_UV).r;
    vec4 scene_view = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
    float inv_w = abs(scene_view.w) > 0.00001 ? (1.0 / scene_view.w) : 1.0;
    scene_view.xyz *= inv_w;
    float depth_diff = VERTEX.z - scene_view.z;
    float soft_fade = clamp(depth_diff / max(0.05, u_soft_particle_range), 0.0, 1.0);

    vec3 sun_dir = normalize(u_sun_dir);
    float age = v_age;

    if (v_type < 0.20) {
        // --- MODE 0: FINER WISPY TAPERED FLAMES ---
        // UV.y = 1.0 at bottom base, 0.0 at rising flame tip
        float flame_y = 1.0 - UV.y;

        // Curling S-wave lick along the rising flame tongue
        float tip_sway = sin(flame_y * 7.5 - u_sim_time * 11.5 + v_seed * 24.0) * 0.24 * pow(flame_y, 1.35);
        float px = p.x - tip_sway;

        // Sharp teardrop taper: fuller rounded base (flame_y ~ 0.18), razor-wispy pinched tip (flame_y -> 1.0)
        float half_width = mix(0.76, 0.09, pow(flame_y, 0.82)) * smoothstep(0.0, 0.14, flame_y);
        float norm_x = px / max(0.04, half_width);
        float base_shape = 1.0 - clamp(norm_x * norm_x + pow(max(0.0, flame_y - 0.15) / 0.85, 1.55) * 0.55, 0.0, 1.6);

        vec3 n_pos = v_world_pos * 1.75 - u_wind_vec * (u_sim_time * 0.34) - vec3(0.0, u_sim_time * 3.8, v_seed * 11.0);
        float turb = fbm3d(n_pos + vec3(0.0, -flame_y * 1.1, 0.0));
        float fine_wisp = snoise3d(n_pos * 2.85 + vec3(turb * 1.4, -u_sim_time * 2.2, 0.0)) * 0.5 + 0.5;

        // Carve crisp wispy flame licks & detached glowing tips
        float mask = base_shape + (turb - 0.46) * (0.68 * u_turbulence) + (fine_wisp - 0.50) * 0.34;
        mask -= age * 0.58 + flame_y * 0.26;

        float alpha = smoothstep(0.05, 0.38, mask);
        float life_env = smoothstep(0.0, 0.09, age) * (1.0 - smoothstep(0.58, 1.0, age));
        alpha *= life_env * soft_fade * slice_fade;

        if (alpha <= 0.015) {
            discard;
        }

        // Concentrate white-yellow hot core tightly in lower center; rich deep orange/crimson wispy tongues above
        float core_heat = clamp(mask * 0.90 * v_intensity * mix(1.18, 0.32, pow(flame_y, 0.78)), 0.0, 1.0);
        vec3 col = blackbody_flame(pow(core_heat, 1.18)) * (u_flame_emission * 0.50);

        ALBEDO = col;
        ALPHA = clamp(alpha * 0.92, 0.0, 1.0);
    } else if (v_type < 0.45) {
        // --- MODE 1: GLOWING HOT ORANGE-GOLD EMBER SPARKS ---
        // Elongated bright hot core streak
        float spark_d = length(vec2(p.x * 2.4, p.y));
        float core = 1.0 - smoothstep(0.12, 0.92, spark_d);
        float twinkle = 0.62 + 0.38 * sin(u_sim_time * 26.0 + v_seed * 63.0);
        float life_env = smoothstep(0.0, 0.06, age) * (1.0 - smoothstep(0.55, 1.0, age));
        float alpha = core * life_env * soft_fade * slice_fade;

        if (alpha <= 0.02) {
            discard;
        }

        float ember_temp = clamp((1.0 - age * 0.72) * (0.55 + 0.45 * core) * twinkle, 0.0, 1.0);
        vec3 ember_col = mix(vec3(2.2, 0.32, 0.02), vec3(5.2, 3.6, 1.1), ember_temp) * (0.85 + 0.45 * v_intensity);

        ALBEDO = ember_col;
        ALPHA = clamp(alpha * 0.96, 0.0, 1.0);
    } else if (v_type < 0.80) {
        // --- MODE 2: TALL CONTINUOUS WIND-BENT DARK SMOKE PLUMES ---
        vec3 n_pos = v_world_pos * 0.58 - u_wind_vec * (u_sim_time * 0.14) - vec3(0.0, u_sim_time * 0.95, v_seed * 17.0);
        float n1 = fbm3d(n_pos);
        float n2 = fbm3d(n_pos * 2.05 + vec3(n1 * 1.05, -u_sim_time * 0.45, 3.1));

        float radial = 1.0 - r2;
        float erode = mix(0.12, 0.56, pow(age, 1.15));
        float wisp = radial + (n1 - 0.46) * 0.78 + (n2 - 0.50) * 0.32;
        float density = smoothstep(erode, erode + 0.46, wisp);

        float life_env = smoothstep(0.0, 0.10, age) * (1.0 - smoothstep(0.62, 1.0, age));
        float alpha = density * life_env * u_smoke_density * clamp(v_intensity * 0.76, 0.35, 1.05) * soft_fade * slice_fade;

        if (alpha <= 0.01) {
            discard;
        }

        // Sculpted 3D volumetric normal for rich studio daylight contrast against pale concrete
        vec3 view_n = normalize(vec3(p.x + (n1 - 0.5) * 0.90, -p.y + (n2 - 0.5) * 0.90, sqrt(max(0.02, 1.0 - r2))));
        vec3 world_n = normalize((INV_VIEW_MATRIX * vec4(view_n, 0.0)).xyz);

        float sun_wrap = clamp(dot(world_n, sun_dir) * 0.5 + 0.5, 0.0, 1.0);
        float rim_scatter = pow(1.0 - sqrt(max(0.0, 1.0 - r2)), 2.1) * (0.28 + 0.72 * sun_wrap);

        // Deep dramatic soot-black shadowed core -> crisp sun-lit slate billows
        vec3 dark_soot = vec3(0.038, 0.042, 0.050);
        vec3 lit_smoke = vec3(0.31, 0.32, 0.34);
        vec3 sky_fill = vec3(0.11, 0.13, 0.16) * clamp(world_n.y * 0.5 + 0.5, 0.0, 1.0);
        vec3 smoke_col = mix(dark_soot, lit_smoke, pow(sun_wrap, 1.30)) + sky_fill * 0.28 + vec3(0.15, 0.145, 0.14) * rim_scatter;

        // Warm fiery bounce glow illuminating dark smoke undersides near active flames
        float fire_under = max(0.0, -world_n.y * 0.85 + 0.22) * (1.0 - smoothstep(0.0, 0.34, age)) * clamp(v_intensity, 0.35, 1.6);
        smoke_col += vec3(1.15, 0.34, 0.04) * (fire_under * 0.52);

        ALBEDO = smoke_col;
        ALPHA = clamp(alpha, 0.0, 0.91);
    } else {
        // --- MODE 3: DRAMATIC DENSE BRIGHT-WHITE BILLOWING STEAM TOWERS ---
        vec3 n_pos = v_world_pos * 0.78 - u_wind_vec * (u_sim_time * 0.18) - vec3(0.0, u_sim_time * 1.55, v_seed * 23.0);
        float n1 = fbm3d(n_pos);
        float n2 = snoise3d(n_pos * 2.25 + vec3(n1 * 0.95)) * 0.5 + 0.5;

        float radial = 1.0 - r2;
        float erode = mix(0.08, 0.58, pow(age, 1.10));
        float vapor = radial + (n1 - 0.44) * 0.72 + (n2 - 0.50) * 0.26;
        float density = smoothstep(erode, erode + 0.40, vapor);

        float life_env = smoothstep(0.0, 0.07, age) * (1.0 - smoothstep(0.50, 1.0, age));
        float alpha = density * life_env * u_steam_density * clamp(v_intensity * 0.88, 0.50, 1.15) * soft_fade * slice_fade;

        if (alpha <= 0.01) {
            discard;
        }

        // Bold cumulus self-shadowing: cool slate-blue shadowed undersides contrasting against dazzling sunlit white crowns
        vec3 view_n = normalize(vec3(p.x + (n1 - 0.5) * 0.85, -p.y + (n2 - 0.5) * 0.85, sqrt(max(0.02, 1.0 - r2))));
        vec3 world_n = normalize((INV_VIEW_MATRIX * vec4(view_n, 0.0)).xyz);

        float sun_wrap = clamp(dot(world_n, sun_dir) * 0.5 + 0.5, 0.0, 1.0);
        float top_crown = clamp(world_n.y * 0.5 + 0.5, 0.0, 1.0);
        float silver_rim = pow(1.0 - sqrt(max(0.0, 1.0 - r2)), 1.85);

        vec3 steam_shadow = vec3(0.52, 0.59, 0.68);
        vec3 steam_mid = vec3(0.92, 0.95, 0.98);
        vec3 steam_crown = vec3(1.18, 1.20, 1.24);
        vec3 steam_col = mix(steam_shadow, steam_mid, pow(sun_wrap, 1.1));
        steam_col = mix(steam_col, steam_crown, smoothstep(0.45, 0.95, sun_wrap * 0.65 + top_crown * 0.35));
        steam_col += vec3(0.18, 0.19, 0.21) * silver_rim;

        ALBEDO = steam_col;
        ALPHA = clamp(alpha, 0.0, 0.94);
    }
}
