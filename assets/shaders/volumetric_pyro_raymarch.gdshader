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

// World-space AABB of the 64x44x64 pyro volume
uniform vec3 u_vol_min = vec3(-28.0, 0.0, -28.0);
uniform vec3 u_vol_max = vec3(28.0, 34.0, 28.0);

// Lighting & Houdini pyro artistic parameters (live-synced with LightingPreset & F1 Customizer)
uniform vec3 u_sun_dir = vec3(0.49, 0.72, 0.49);
uniform vec3 u_sun_color = vec3(1.22, 1.18, 1.10);
uniform vec3 u_ambient_color = vec3(0.62, 0.68, 0.78);
uniform vec3 u_dust_tint = vec3(0.76, 0.71, 0.64);
uniform float u_smoke_density : hint_range(0.0, 3.0) = 1.25;
uniform float u_steam_density : hint_range(0.0, 3.0) = 1.30;
uniform float u_turbulence : hint_range(0.0, 3.0) = 1.25;
uniform float u_fire_intensity : hint_range(0.5, 8.0) = 3.8;
uniform int u_step_count : hint_range(32, 112) = 72;

// --- Fast 3D Procedural Value FBM & Domain-Warped Billowing Curl Noise ---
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

// 3-octave billowing Houdini cauliflower noise with crisp torn crevices
float fbm_billow(vec3 p) {
    float n0 = noise3d_fast(p);
    float n1 = noise3d_fast(p * 2.17 + vec3(17.3, 9.1, 23.7));
    float n2 = noise3d_fast(p * 4.53 + vec3(5.7, 31.9, 11.3));
    float b0 = 1.0 - abs(n0 * 2.0 - 1.0);
    float b1 = 1.0 - abs(n1 * 2.0 - 1.0);
    return b0 * 0.50 + b1 * 0.32 + n2 * 0.18;
}

// Saturated AgX-resistant Blackbody radiation curve strictly above ignition threshold (1.35):
// Deep crimson -> electric blazing flame orange -> hot gold -> blinding incandescent white-yellow core
// Low blue/green midtone ratios completely prevent pastel-peach AgX washout!
vec3 blackbody_fire_saturated(float fire_t) {
    float t = clamp(fire_t, 0.0, 1.0);
    vec3 c_crimson = vec3(1.25, 0.030, 0.002); // deep glowing red-crimson edge
    vec3 c_orange  = vec3(5.80, 0.680, 0.014); // vivid electric flame orange
    vec3 c_gold    = vec3(12.2, 3.850, 0.180); // incandescent golden-amber
    vec3 c_core    = vec3(20.5, 13.80, 5.200); // blinding white-yellow hot core

    if (t < 0.28) {
        return mix(vec3(0.0), c_crimson, smoothstep(0.0, 0.28, t));
    } else if (t < 0.62) {
        return mix(c_crimson, c_orange, (t - 0.28) / 0.34);
    } else if (t < 0.88) {
        return mix(c_orange, c_gold, (t - 0.62) / 0.26);
    }
    return mix(c_gold, c_core, (t - 0.88) / 0.12);
}

// Henyey-Greenstein anisotropic scattering phase function
float hg_phase(float cos_theta, float g) {
    float g2 = g * g;
    float denom = max(0.05, 1.0 + g2 - 2.0 * g * cos_theta);
    return (1.0 - g2) / (4.0 * 3.14159265 * pow(denom, 1.5));
}

void fragment() {
    // 1. Reconstruct exact world-space camera ray & scene opaque depth
    // Invariant across Telephoto Perspective (16 deg), Wide Perspective, and True Orthographic!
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

    // 2. Ray-AABB intersection against the 3D pyro volume bounds
    vec3 safe_dir = vec3(
        abs(ray_dir.x) < 1e-6 ? 1e-6 : ray_dir.x,
        abs(ray_dir.y) < 1e-6 ? 1e-6 : ray_dir.y,
        abs(ray_dir.z) < 1e-6 ? 1e-6 : ray_dir.z
    );
    vec3 inv_dir = 1.0 / safe_dir;
    vec3 t0_v = (u_vol_min - ray_origin) * inv_dir;
    vec3 t1_v = (u_vol_max - ray_origin) * inv_dir;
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

    // 3. Interleaved Gradient Noise (IGN) ray jitter eliminates slicing bands
    float ign = fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715))));

    int max_steps = clamp(u_step_count, 32, 112);
    float ray_len = t_exit - t_enter;
    float step_size = clamp(ray_len / float(max_steps), 0.14, 0.72);
    float t = t_enter + ign * step_size;

    vec3 wind_scroll = u_wind_vec * (u_sim_time * 0.26);
    vec3 buoy_scroll = vec3(0.0, u_sim_time * 1.95, 0.0);
    float turb = clamp(u_turbulence, 0.35, 3.0);

    vec3 accum_rgb = vec3(0.0);
    float transmittance = 1.0;

    // 5 directional shadow-march distances toward sun for dramatic dark smoke self-shadowing
    const float light_dists[5] = float[5](0.55, 1.35, 2.50, 4.10, 6.20);
    const float light_weights[5] = float[5](0.85, 1.15, 1.50, 1.90, 2.35);

    // 4. Front-to-Back Volumetric Raymarch Loop
    for (int s = 0; s < 112; s++) {
        if (s >= max_steps || t >= t_exit || transmittance < 0.015) {
            break;
        }

        vec3 pos = ray_origin + ray_dir * t;
        t += step_size;

        if (pos.y > u_slice_y + 1.2) {
            continue;
        }

        vec3 uvw_raw = (pos - u_vol_min) * inv_vol_size;
        vec4 vox_quick = texture(u_volume_tex, uvw_raw);

        // Fast empty-space skip: bypasses all 3D noise & shadow marching in empty air!
        if (vox_quick.r + vox_quick.g + vox_quick.b + vox_quick.a < 0.010) {
            continue;
        }

        // Domain-warped 3D curl displacement shreds voxel blobs into organic curling tendrils!
        vec3 base_noise_p = pos * 0.68 - wind_scroll - buoy_scroll;
        float warp_x = noise3d_fast(base_noise_p * 0.90 + vec3(3.1, 7.4, 1.9)) - 0.5;
        float warp_y = noise3d_fast(base_noise_p * 0.90 + vec3(19.2, 2.8, 11.5)) - 0.5;
        float warp_z = noise3d_fast(base_noise_p * 0.90 + vec3(8.7, 14.3, 27.1)) - 0.5;
        vec3 warp_vec = vec3(warp_x, warp_y, warp_z) * (1.15 * turb);

        vec3 uvw = clamp((pos + warp_vec * 0.95 - u_vol_min) * inv_vol_size, vec3(0.0), vec3(1.0));
        vec4 vox = texture(u_volume_tex, uvw);

        // Multi-scale turbulent billow + high-frequency torn wisps
        float billow = fbm_billow(base_noise_p * 1.12 + warp_vec * 0.95);
        float fine_wisp = noise3d_fast(base_noise_p * 3.15 + warp_vec * 1.55);
        float cloud_shape = billow * 0.72 + fine_wisp * 0.28;

        // Tall upward-stretched flame & vapor curl detail for sharp licking tongues & wispy steam trails
        vec3 rise_p = vec3(pos.x * 1.25, pos.y * 0.62, pos.z * 1.25) - wind_scroll * 1.35 - buoy_scroll * 2.15 + warp_vec * 1.15;
        float flame_curl = fbm_billow(rise_p) * 0.75 + noise3d_fast(rise_p * 2.65) * 0.25;

        float slice_mask = 1.0 - smoothstep(u_slice_y + 0.25, u_slice_y + 1.15, pos.y);

        // STRICT FLAME TEMPERATURE GATE (> 1.05 emits saturated blazing fire; cooler zones stay pure pitch-black soot!)
        float local_temp = max(0.0, vox.r * (0.48 + 1.38 * flame_curl) - (1.0 - flame_curl) * (0.62 * turb)) * slice_mask;
        float fire_t = clamp((local_temp - 1.05) / 2.20, 0.0, 1.0);

        // DARK CHARCOAL SOOT SMOKE: strong turbulent edge erosion carves hollow folds & torn wispy tails!
        float macro_s = clamp(vox.g * u_smoke_density, 0.0, 2.1);
        float smoke_raw = macro_s - (1.0 - cloud_shape) * (0.74 * turb);
        float smoke_val = smoothstep(0.03, 0.34, smoke_raw) * (0.36 + 1.08 * clamp(smoke_raw, 0.0, 1.4)) * slice_mask;
        // Clear soot right inside blazing hot combustion tongues so bright golden fire pops cleanly through black smoke!
        smoke_val *= (1.0 - 0.85 * smoothstep(0.04, 0.55, fire_t));

        // WISPY TRANSLUCENT RISING STEAM: sculpted billowing white vapor with torn rising edges (zero solid clay look!)
        float steam_shape = fbm_billow(vec3(pos.x * 0.92, pos.y * 0.56, pos.z * 0.92) - wind_scroll * 0.9 - buoy_scroll * 1.35 + warp_vec) * 0.72 + fine_wisp * 0.28;
        float macro_st = clamp(vox.b * u_steam_density, 0.0, 2.25);
        float steam_raw = macro_st - (1.0 - steam_shape) * (0.50 * turb);
        float steam_val = smoothstep(0.03, 0.30, steam_raw) * (0.42 + 0.92 * clamp(steam_raw, 0.0, 1.4)) * slice_mask;

        // MINERAL DEMOLITION DUST: airy billowing ground dust with torn translucent edges
        float macro_d = clamp(vox.a * 1.25, 0.0, 1.75);
        float dust_raw = macro_d - (1.0 - cloud_shape) * (0.64 * turb);
        float dust_val = smoothstep(0.03, 0.34, dust_raw) * (0.30 + 0.80 * clamp(dust_raw, 0.0, 1.25)) * slice_mask;

        float matter_density = smoke_val + steam_val + dust_val;
        if (matter_density + fire_t < 0.008) {
            continue;
        }

        // 5. Directional Sun Light-Marching Self-Shadowing + 1-Sample Micro-Relief Crevice Shading
        vec3 scatter_light = vec3(0.0);
        if (matter_density > 0.005) {
            float tau_sun = 0.0;
            for (int ls = 0; ls < 5; ls++) {
                vec3 l_pos = pos + sun_dir * light_dists[ls];
                vec3 l_uvw = (l_pos - u_vol_min) * inv_vol_size;
                if (any(lessThan(l_uvw, vec3(0.0))) || any(greaterThan(l_uvw, vec3(1.0)))) {
                    break;
                }
                vec4 lv = texture(u_volume_tex, l_uvw);
                tau_sun += (lv.g * u_smoke_density * 2.25 + lv.b * u_steam_density * 1.35 + lv.a * 1.35) * light_weights[ls] * 0.40;
            }

            float billow_sun = fbm_billow(base_noise_p * 1.12 + warp_vec * 0.95 + sun_dir * 0.40);
            float micro_lit = clamp(0.54 + (billow_sun - billow) * 2.55, 0.14, 1.42);

            float direct_trans = exp(-tau_sun) * micro_lit;
            float multi_trans = max(direct_trans, 0.30 * exp(-tau_sun * 0.30) * (0.70 + 0.30 * micro_lit));
            float powder = 1.0 - 0.38 * exp(-matter_density * 2.2);
            float height_ao = clamp(0.35 + 0.65 * smoothstep(0.0, 12.0, pos.y), 0.35, 1.0);

            // STRICTLY LOCALIZED internal fire-in-smoke illumination (hot underside crevices ONLY!
            // Never washes outer smoke shell peach — thick outer soot stays rich charcoal-black!)
            vec3 below_uvw = clamp(uvw - vec3(0.0, 0.026, 0.0), vec3(0.0), vec3(1.0));
            float hot_neighbor = max(vox.r, texture(u_volume_tex, below_uvw).r);
            float local_fire_scatter = smoothstep(1.35, 3.00, hot_neighbor) * exp(-smoke_val * 2.45);
            vec3 internal_fire = vec3(3.6, 0.48, 0.015) * (local_fire_scatter * 0.90);

            // Rich deep charcoal-black soot albedo (unmistakable dark smoke contrast in studio daylight!)
            vec3 smoke_albedo = vec3(0.048, 0.052, 0.062);
            vec3 steam_albedo = vec3(1.08, 1.10, 1.14);
            vec3 dust_albedo = u_dust_tint * 0.88;

            vec3 smoke_lit = smoke_albedo * (u_sun_color * (direct_trans * phase_smoke * 0.85 + multi_trans * 0.38) * powder
                           + u_ambient_color * (0.36 * height_ao * (0.60 + 0.40 * billow)))
                           + internal_fire;

            // Crisp sunlit white cumulus vapor with cool slate-blue self-shadowed folds so steam pops on bright concrete!
            vec3 steam_shadow_amb = mix(vec3(0.38, 0.46, 0.58), u_ambient_color * 0.95, height_ao);
            vec3 steam_lit = steam_albedo * (u_sun_color * (direct_trans * phase_steam * 1.05 + multi_trans * 0.82) * powder
                           + steam_shadow_amb * (0.46 * (0.52 + 0.48 * billow)));

            vec3 dust_lit = dust_albedo * (u_sun_color * (direct_trans * phase_smoke * 0.82 + multi_trans * 0.54) * powder
                          + u_ambient_color * (0.44 * height_ao * (0.60 + 0.40 * billow)))
                          + internal_fire * 0.22;

            float inv_matter = 1.0 / max(0.0001, matter_density);
            scatter_light = (smoke_lit * smoke_val + steam_lit * steam_val + dust_lit * dust_val) * inv_matter;
        }

        // 6. Blazing Saturated Incandescent Fire Emission (strictly where local_temp > 1.05)
        vec3 fire_emission = vec3(0.0);
        float fire_sigma = 0.0;
        if (fire_t > 0.001) {
            fire_emission = blackbody_fire_saturated(fire_t) * (u_fire_intensity * 0.52);
            fire_sigma = fire_t * 0.55;
        }

        // Balanced Beer-Lambert extinction: dense dark charcoal smoke, airy translucent steam & dust
        float matter_sigma = smoke_val * 1.75 + steam_val * 1.28 + dust_val * 0.96;
        float sigma_t = matter_sigma + fire_sigma;
        float step_trans = exp(-sigma_t * step_size);
        float step_alpha = 1.0 - step_trans;

        vec3 step_radiance = vec3(0.0);
        if (sigma_t > 0.0001) {
            step_radiance = (scatter_light * matter_sigma + fire_emission * 1.45) * (step_alpha / sigma_t);
        } else {
            step_radiance = fire_emission * step_size;
        }

        accum_rgb += transmittance * step_radiance;
        transmittance *= step_trans;
    }

    float out_alpha = clamp(1.0 - transmittance, 0.0, 1.0);
    if (out_alpha < 0.004 && dot(accum_rgb, vec3(1.0)) < 0.005) {
        discard;
    }

    // Un-premultiply for hardware blend_mix -> exact physical radiative transfer (accum_rgb + bg * transmittance)
    float safe_alpha = max(out_alpha, 0.004);
    ALBEDO = accum_rgb / safe_alpha;
    ALPHA = out_alpha;
}
