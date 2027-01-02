shader_type spatial;
render_mode blend_mix, depth_draw_never, depth_test_disabled, cull_front, unshaded, shadows_disabled;

// Global simulation uniforms synced by SandboxServices & ElementalFireEngine
global uniform vec3 u_wind_vec;
global uniform float u_sim_time;
global uniform float u_slice_y;

// Scene opaque depth for exact 3D occlusion in BOTH Telephoto Perspective & True Orthographic modes
uniform sampler2D depth_texture : hint_depth_texture, repeat_disable, filter_nearest;

// Live 3D Eulerian Pyro Volume Texture (RGBAHalf: R=Temp, G=Smoke, B=Steam, A=Dust)
uniform sampler3D u_volume_tex : filter_linear, repeat_disable;

// World-space AABB of the 3D pyro volume & tight active-plume bounds (skips empty air!)
uniform vec3 u_vol_min = vec3(-28.0, 0.0, -28.0);
uniform vec3 u_vol_max = vec3(28.0, 34.0, 28.0);
uniform vec3 u_active_min = vec3(-28.0, 0.0, -28.0);
uniform vec3 u_active_max = vec3(28.0, 34.0, 28.0);

// Lighting & Houdini pyro artistic parameters (live-synced with LightingPreset & F1 Customizer)
uniform vec3 u_sun_dir = vec3(0.49, 0.72, 0.49);
uniform vec3 u_sun_color = vec3(1.22, 1.18, 1.10);
uniform vec3 u_ambient_color = vec3(0.62, 0.68, 0.78);
uniform vec3 u_dust_tint = vec3(0.76, 0.71, 0.64);
// Half-res per-voxel material dust tint (RGB8; black = untinted -> fall back to u_dust_tint)
uniform sampler3D u_dust_tint_tex : filter_linear, repeat_disable;
uniform float u_smoke_density : hint_range(0.0, 3.0) = 0.92;
uniform float u_steam_density : hint_range(0.0, 3.0) = 1.30;
uniform float u_turbulence : hint_range(0.0, 3.0) = 1.25;
uniform float u_fire_intensity : hint_range(0.5, 8.0) = 1.05;
uniform int u_step_count : hint_range(16, 64) = 30;

// --- Fast 3D Procedural Value Noise & Lightweight 2-Octave Billow ---
float hash31(vec3 p) {
    p = fract(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float noise3d_fast(vec3 x) {
    vec3 i = floor(x);
    vec3 f = fract(x);
    vec3 u = f * f * (3.0 - 2.0 * f);

    float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
    float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
    float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
    float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
    float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
    float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
    float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
    float n111 = hash31(i + vec3(1.0, 1.0, 1.0));

    float nx00 = mix(n000, n100, u.x);
    float nx10 = mix(n010, n110, u.x);
    float nx01 = mix(n001, n101, u.x);
    float nx11 = mix(n011, n111, u.x);

    float nxy0 = mix(nx00, nx10, u.y);
    float nxy1 = mix(nx01, nx11, u.y);
    return mix(nxy0, nxy1, u.z);
}

// Fast 2-octave billowing noise (less high-frequency noise cost, cleaner softer puffs!)
float fbm_billow_lite(vec3 p) {
    float n0 = noise3d_fast(p);
    float n1 = noise3d_fast(p * 2.13 + vec3(17.3, 9.1, 23.7));
    float b0 = 1.0 - abs(n0 * 2.0 - 1.0);
    return b0 * 0.65 + n1 * 0.35;
}

// AgX-calibrated Two-Regime Physical Blackbody Radiation:
//   Regime 1 (T = 0.75..2.85): Rich, saturated fiery wood flames (crimson -> orange -> warm amber)
//   Regime 2 (T = 2.95..4.60): Blinding incandescent white-yellow plasma strictly inside explosion cores
vec3 blackbody_fire_agx(float temp) {
    vec3 c_crimson = vec3(1.65, 0.055, 0.002);
    vec3 c_orange  = vec3(4.30, 0.680, 0.015);
    vec3 c_amber   = vec3(6.40, 2.350, 0.110);
    vec3 c_plasma  = vec3(18.5, 13.00, 4.800);

    if (temp < 1.15) {
        return mix(vec3(0.0), c_crimson, smoothstep(0.72, 1.15, temp));
    } else if (temp < 1.75) {
        return mix(c_crimson, c_orange, (temp - 1.15) / 0.60);
    } else if (temp < 2.75) {
        return mix(c_orange, c_amber, (temp - 1.75) / 1.00);
    }
    return mix(c_amber, c_plasma, smoothstep(2.90, 4.35, temp));
}

// Henyey-Greenstein anisotropic scattering phase function
float hg_phase(float cos_theta, float g) {
    float g2 = g * g;
    float denom = max(0.05, 1.0 + g2 - 2.0 * g * cos_theta);
    return (1.0 - g2) / (4.0 * 3.14159265 * pow(denom, 1.5));
}

void fragment() {
    // 1. Reconstruct exact world-space camera ray & scene opaque depth
    vec2 ndc_xy = SCREEN_UV * 2.0 - 1.0;

    vec4 p0 = INV_PROJECTION_MATRIX * vec4(ndc_xy, 1.0, 1.0);
    p0.xyz /= p0.w;
    vec4 p1 = INV_PROJECTION_MATRIX * vec4(ndc_xy, 0.01, 1.0);
    p1.xyz /= p1.w;

    bool reverse_z = p0.z > p1.z;
    vec3 ray_origin_view = reverse_z ? p0.xyz : p1.xyz;
    vec3 ray_far_view = reverse_z ? p1.xyz : p0.xyz;
    vec3 ray_dir_view = normalize(ray_far_view - ray_origin_view);

    float raw_depth = texture(depth_texture, SCREEN_UV).r;
    bool hit_scene = reverse_z ? (raw_depth > 0.00001) : (raw_depth < 0.99999);
    float scene_dist = 1e6;
    if (hit_scene) {
        vec4 scene_view = INV_PROJECTION_MATRIX * vec4(ndc_xy, raw_depth, 1.0);
        scene_view.xyz /= scene_view.w;
        scene_dist = max(0.0, dot(scene_view.xyz - ray_origin_view, ray_dir_view));
    }

    vec3 ray_origin = (INV_VIEW_MATRIX * vec4(ray_origin_view, 1.0)).xyz;
    vec3 ray_dir = normalize((INV_VIEW_MATRIX * vec4(ray_dir_view, 0.0)).xyz);

    // 2. Ray-AABB intersection against TIGHT active fire/smoke bounds (skips empty air across the map!)
    vec3 safe_dir = vec3(
        abs(ray_dir.x) < 1e-6 ? 1e-6 : ray_dir.x,
        abs(ray_dir.y) < 1e-6 ? 1e-6 : ray_dir.y,
        abs(ray_dir.z) < 1e-6 ? 1e-6 : ray_dir.z
    );
    vec3 inv_dir = 1.0 / safe_dir;
    vec3 t0_v = (u_active_min - ray_origin) * inv_dir;
    vec3 t1_v = (u_active_max - ray_origin) * inv_dir;
    vec3 tmin_v = min(t0_v, t1_v);
    vec3 tmax_v = max(t0_v, t1_v);

    float t_enter = max(max(tmin_v.x, tmin_v.y), max(tmin_v.z, 0.0));
    float t_exit = min(min(tmax_v.x, tmax_v.y), min(tmax_v.z, scene_dist));

    if (t_exit <= t_enter + 0.01) {
        discard;
    }

    vec3 vol_size = max(vec3(0.01), u_vol_max - u_vol_min);
    vec3 inv_vol_size = 1.0 / vol_size;
    vec3 sun_dir = normalize(u_sun_dir);
    float cos_theta = dot(ray_dir, sun_dir);

    float phase_smoke = mix(hg_phase(cos_theta, -0.22), hg_phase(cos_theta, 0.46), 0.62) * 4.0;
    float phase_steam = mix(hg_phase(cos_theta, -0.12), hg_phase(cos_theta, 0.58), 0.70) * 4.5;

    // 3. Interleaved Gradient Noise (IGN) ray jitter eliminates slicing bands even at low step counts
    float ign = fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715))));

    int max_steps = clamp(u_step_count, 16, 64);
    float ray_len = t_exit - t_enter;
    float step_size = max(0.22, ray_len / float(max_steps));
    float t = t_enter + ign * step_size;

    vec3 flame_wind_scroll = u_wind_vec * (u_sim_time * 0.22);
    vec3 flame_buoy_scroll = vec3(0.0, u_sim_time * 3.10, 0.0);
    float turb = clamp(u_turbulence, 0.35, 2.5);

    vec3 accum_rgb = vec3(0.0);
    float transmittance = 1.0;

    // 2 directional shadow-march taps toward sun (fast soft self-shadowing!)
    const float light_dists[2] = float[2](1.10, 3.20);
    const float light_weights[2] = float[2](1.45, 2.35);

    // 4. Lightweight Front-to-Back Volumetric Raymarch Loop
    for (int s = 0; s < 64; s++) {
        if (s >= max_steps || t >= t_exit || transmittance < 0.025) {
            break;
        }

        vec3 pos = ray_origin + ray_dir * t;
        t += step_size;

        if (pos.y > u_slice_y + 1.2) {
            continue;
        }

        vec3 uvw = clamp((pos - u_vol_min) * inv_vol_size, vec3(0.0), vec3(1.0));
        vec4 vox = texture(u_volume_tex, uvw);

        // Fast empty-space skip: bypasses all noise & shading in empty air!
        if (vox.r + vox.g + vox.b + vox.a < 0.012) {
            continue;
        }

        float slice_mask = 1.0 - smoothstep(u_slice_y + 0.25, u_slice_y + 1.15, pos.y);

        // Single shared world-locked 2-octave billow for smoke/steam/dust (ZERO texture swimming!)
        float billow = fbm_billow_lite(pos * 0.62);

        // Active fire tongues lick upward dynamically (branch-skipped whenever no fire is present!)
        float local_temp = 0.0;
        float fire_active = 0.0;
        if (vox.r > 0.08) {
            vec3 flame_p = vec3(pos.x * 1.65, pos.y * 0.58, pos.z * 1.65) - flame_wind_scroll - flame_buoy_scroll;
            float flame_lick = fbm_billow_lite(flame_p);
            local_temp = max(0.0, vox.r * (0.72 + 0.96 * flame_lick) - (1.0 - flame_lick) * (0.40 * turb)) * slice_mask;
            fire_active = smoothstep(0.74, 1.15, local_temp);
        }

        // DARK CHARCOAL SOOT SMOKE: physical 3D fluid motion with soft organic edge breakup
        float macro_s = clamp(vox.g * u_smoke_density, 0.0, 2.1);
        float smoke_raw = macro_s - (1.0 - billow) * 0.22 * smoothstep(0.0, 0.45, macro_s);
        float smoke_alt_fade = 1.0 - smoothstep(19.0, 31.5, pos.y);
        float smoke_val = smoothstep(0.014, 0.44, smoke_raw) * (0.36 + 0.96 * clamp(smoke_raw, 0.0, 1.40)) * smoke_alt_fade * slice_mask;
        smoke_val *= (1.0 - 0.92 * smoothstep(0.50, 1.45, max(vox.r, local_temp)));

        // WISPY TRANSLUCENT VAPOR MIST (reuses shared billow)
        float steam_val = 0.0;
        if (vox.b > 0.01) {
            float steam_alt_fade = 1.0 - smoothstep(11.0, 17.5, pos.y);
            float macro_st = clamp(vox.b * u_steam_density, 0.0, 1.90);
            float steam_raw = macro_st * (0.58 + 0.42 * smoothstep(0.16, 0.72, billow)) - (1.0 - billow) * 0.18;
            steam_val = smoothstep(0.06, 0.54, steam_raw) * (0.28 + 0.65 * clamp(steam_raw, 0.0, 1.25)) * steam_alt_fade * slice_mask;
        }

        // MINERAL DEMOLITION DUST (reuses shared billow)
        float dust_val = 0.0;
        if (vox.a > 0.01) {
            float macro_d = clamp(vox.a * 0.96, 0.0, 1.45);
            float dust_raw = macro_d - (1.0 - billow) * 0.24;
            dust_val = smoothstep(0.03, 0.34, dust_raw) * (0.28 + 0.70 * clamp(dust_raw, 0.0, 1.20)) * slice_mask;
        }

        float matter_density = smoke_val + steam_val + dust_val;
        if (matter_density + fire_active < 0.010) {
            continue;
        }

        // 5. Fast 2-Tap Directional Sun Self-Shadowing
        vec3 scatter_light = vec3(0.0);
        if (matter_density > 0.006) {
            float tau_sun = 0.0;
            for (int ls = 0; ls < 2; ls++) {
                vec3 l_pos = pos + sun_dir * light_dists[ls];
                vec3 l_uvw = (l_pos - u_vol_min) * inv_vol_size;
                if (any(lessThan(l_uvw, vec3(0.0))) || any(greaterThan(l_uvw, vec3(1.0)))) {
                    break;
                }
                vec4 lv = texture(u_volume_tex, l_uvw);
                tau_sun += (lv.g * u_smoke_density * 2.35 + lv.b * u_steam_density * 0.85 + lv.a * 1.35) * light_weights[ls] * 0.44;
            }

            float direct_trans = exp(-tau_sun);
            float multi_trans = max(direct_trans, 0.32 * exp(-tau_sun * 0.32));
            float powder = 1.0 - 0.34 * exp(-matter_density * 2.2);
            float height_ao = clamp(0.35 + 0.65 * smoothstep(0.0, 12.0, pos.y), 0.35, 1.0);

            // Localized underside fire-in-smoke glow
            vec3 below_uvw = clamp(uvw - vec3(0.0, 0.032, 0.0), vec3(0.0), vec3(1.0));
            float hot_neighbor = max(vox.r, texture(u_volume_tex, below_uvw).r);
            float local_fire_scatter = smoothstep(1.30, 2.80, hot_neighbor) * exp(-smoke_val * 2.65);
            vec3 internal_fire = vec3(2.8, 0.36, 0.012) * (local_fire_scatter * 0.72);

            vec3 smoke_albedo = mix(vec3(0.115, 0.122, 0.138), vec3(0.048, 0.052, 0.060), smoothstep(0.05, 0.55, smoke_val));
            vec3 steam_albedo = vec3(0.82, 0.85, 0.89);

            vec3 dust_albedo = u_dust_tint * 0.88;
            if (dust_val > 0.005) {
                vec3 voxel_tint = texture(u_dust_tint_tex, uvw).rgb;
                float tint_max = max(voxel_tint.r, max(voxel_tint.g, voxel_tint.b));
                float tint_w = smoothstep(0.03, 0.30, tint_max);
                vec3 voxel_albedo = (voxel_tint / max(0.0001, tint_max)) * max(tint_max, 0.42);
                dust_albedo = mix(u_dust_tint, voxel_albedo, tint_w) * 0.88;
            }

            vec3 smoke_lit = smoke_albedo * (u_sun_color * (direct_trans * phase_smoke * 0.85 + multi_trans * 0.40) * powder
                           + u_ambient_color * (0.36 * height_ao * (0.62 + 0.38 * billow)))
                           + internal_fire;

            vec3 steam_shadow_amb = mix(vec3(0.42, 0.48, 0.56), u_ambient_color * 0.82, height_ao);
            vec3 steam_lit = steam_albedo * (u_sun_color * (direct_trans * phase_steam * 0.55 + multi_trans * 0.58)
                           + steam_shadow_amb * (0.48 * (0.58 + 0.42 * billow)));

            vec3 dust_lit = dust_albedo * (u_sun_color * (direct_trans * phase_smoke * 0.82 + multi_trans * 0.54) * powder
                          + u_ambient_color * (0.44 * height_ao * (0.62 + 0.38 * billow)))
                          + internal_fire * 0.20;

            float inv_matter = 1.0 / max(0.0001, matter_density);
            scatter_light = (smoke_lit * smoke_val + steam_lit * steam_val + dust_lit * dust_val) * inv_matter;
        }

        // 6. Energy-Conserving AgX Physical Blackbody Fire
        vec3 fire_radiance = vec3(0.0);
        float fire_sigma = 0.0;
        if (local_temp > 0.72) {
            fire_radiance = blackbody_fire_agx(local_temp) * u_fire_intensity;
            fire_sigma = clamp(smoothstep(0.72, 1.90, local_temp) * 1.55, 0.08, 1.65);
        }

        float matter_sigma = smoke_val * 1.32 + steam_val * 0.54 + dust_val * 0.72;
        float sigma_t = matter_sigma + fire_sigma;
        float step_trans = exp(-sigma_t * step_size);
        float step_alpha = 1.0 - step_trans;

        vec3 step_radiance = vec3(0.0);
        if (sigma_t > 0.0001) {
            step_radiance = (scatter_light * matter_sigma + fire_radiance * fire_sigma) * (step_alpha / sigma_t);
        }

        accum_rgb += transmittance * step_radiance;
        transmittance *= step_trans;
    }

    float out_alpha = clamp(1.0 - transmittance, 0.0, 1.0);
    if (out_alpha < 0.005 && dot(accum_rgb, vec3(1.0)) < 0.005) {
        discard;
    }

    float safe_alpha = max(out_alpha, 0.005);
    ALBEDO = accum_rgb / safe_alpha;
    ALPHA = out_alpha;
}
