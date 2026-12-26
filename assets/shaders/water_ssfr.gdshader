shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled, unshaded;

// Engine 2: Houdini-Style Screen-Space Liquid / Fluid Surface Shader (Orthographic Isometric Forward+)
// Renders coalesced GPU PBF water volumes via world-space-coherent metaball liquid normals:
//   - Deep-teal (#0A5E7C) -> vibrant mid-cyan (#158DB2) -> luminous shallow cyan (#3CC6E8) Beer-Lambert body
//   - Orthographic-safe INV_PROJECTION_MATRIX scene depth reconstruction
//   - Screen-space background refraction distortion (QualityPreset.WaterRefraction)
//   - World-space coherent ripple normals + Fresnel studio sky reflection (zero soap-bubble rims!)
//   - Razor-sharp sun specular glints & subtle wet-ground contact shading
//   - Velocity + turbulence world-coherent white foam crests (QualityPreset.WaterFoam)
//   - Ultra-tier animated shallow caustics glints (QualityPreset.WaterCaustics)
//   - Smooth 0.5s misty evaporation fade during Hold-Ctrl+Z time rewind
//   - Architectural Y-layer slice clipping via global u_slice_y

global uniform float u_slice_y;
global uniform float u_sim_time;
global uniform vec3 u_wind_vec;

uniform sampler2D screen_tex : hint_screen_texture, repeat_disable, filter_linear_mipmap;
uniform sampler2D depth_tex : hint_depth_texture, repeat_disable, filter_nearest;

uniform vec3 u_deep_color : source_color = vec3(0.039, 0.369, 0.486);     // #0A5E7C
uniform vec3 u_mid_color : source_color = vec3(0.082, 0.553, 0.698);      // #158DB2
uniform vec3 u_shallow_color : source_color = vec3(0.235, 0.776, 0.910);  // #3CC6E8
uniform vec3 u_foam_color : source_color = vec3(0.965, 0.990, 1.000);
uniform vec3 u_sky_zenith : source_color = vec3(0.920, 0.960, 0.995);
uniform vec3 u_sky_horizon : source_color = vec3(0.740, 0.870, 0.945);

uniform float u_refraction_strength : hint_range(0.0, 0.08) = 0.026;
uniform float u_absorption_scale : hint_range(0.1, 4.0) = 1.65;
uniform float u_foam_intensity : hint_range(0.0, 2.0) = 1.25;
uniform float u_evap_alpha : hint_range(0.0, 1.0) = 1.0;

uniform float u_enable_refraction : hint_range(0.0, 1.0) = 1.0;
uniform float u_enable_foam : hint_range(0.0, 1.0) = 1.0;
uniform float u_enable_caustics : hint_range(0.0, 1.0) = 0.0;
uniform float u_blur_softness : hint_range(0.5, 2.0) = 1.15;

varying vec3 v_world_pos;
varying vec4 v_custom; // r = foam, g = speed_norm, b = life_alpha, a = density_norm
varying float v_particle_scale;

float hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

float value_noise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = hash21(i);
    float b = hash21(i + vec2(1.0, 0.0));
    float c = hash21(i + vec2(0.0, 1.0));
    float d = hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

float fbm2(vec2 p) {
    float v = value_noise(p) * 0.65;
    v += value_noise(p * 2.13 + vec2(5.7, 3.1)) * 0.35;
    return v;
}

float caustic_pattern(vec2 uv, float t) {
    vec2 p1 = uv * 2.0 + vec2(t * 0.52, -t * 0.38);
    vec2 p2 = uv * 2.6 + vec2(-t * 0.44, t * 0.58);
    float n1 = sin(p1.x + sin(p1.y * 1.4)) * cos(p1.y + cos(p1.x * 1.3));
    float n2 = sin(p2.y - cos(p2.x * 1.5)) * cos(p2.x + sin(p2.y * 1.2));
    return pow(clamp(0.5 + 0.5 * (n1 * n2), 0.0, 1.0), 3.5);
}

void vertex() {
    vec3 world_center = (MODEL_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
    float sx = length(MODEL_MATRIX[0].xyz);
    float sy = length(MODEL_MATRIX[1].xyz);
    float sz = length(MODEL_MATRIX[2].xyz);

    v_world_pos = world_center;
    v_custom = INSTANCE_CUSTOM;
    v_particle_scale = sx;

    // Camera-aligned billboard matrix in view space (orthographic-exact)
    MODELVIEW_MATRIX = VIEW_MATRIX * mat4(
        INV_VIEW_MATRIX[0] * sx,
        INV_VIEW_MATRIX[1] * sy,
        INV_VIEW_MATRIX[2] * sz,
        MODEL_MATRIX[3]
    );
}

void fragment() {
    // Architectural Y-layer slice clipping
    if (v_world_pos.y > u_slice_y + 0.15) {
        discard;
    }

    float life = clamp(v_custom.b * u_evap_alpha, 0.0, 1.0);
    if (life <= 0.01) {
        discard;
    }

    // Smooth metaball sphere impostor disc coordinates
    vec2 quad_p = UV * 2.0 - 1.0;
    float r2 = dot(quad_p, quad_p);
    if (r2 >= 1.0) {
        discard;
    }

    float nz = sqrt(max(0.0001, 1.0 - r2));
    vec3 sphere_n = normalize(vec3(quad_p.x, -quad_p.y, nz));

    // Coalesce adjacent particles into a continuous horizontal liquid sheet when densely pooled:
    // blend curved droplet normal toward world +Y up + world-space coherent animated wave ripples!
    float density_norm = clamp(v_custom.a, 0.0, 1.5);
    float pool_coalesce = smoothstep(0.12, 0.72, density_norm);
    vec3 up_view = normalize((VIEW_MATRIX * vec4(0.0, 1.0, 0.0, 0.0)).xyz);

    // World-space fragment position estimate for seamless multi-particle wave ripples
    vec3 frag_world = v_world_pos
        + (INV_VIEW_MATRIX[0].xyz * quad_p.x - INV_VIEW_MATRIX[1].xyz * quad_p.y) * (v_particle_scale * 0.5);

    vec2 wind_drift = u_wind_vec.xz * 0.08 * u_sim_time;
    vec2 wave_uv = frag_world.xz * 1.35 + vec2(u_sim_time * 0.85, -u_sim_time * 0.62) + wind_drift;
    float w_x = (fbm2(wave_uv) - 0.5) * 0.36;
    float w_y = (fbm2(wave_uv + vec2(19.4, 7.2)) - 0.5) * 0.36;
    float w_crest = sin(frag_world.x * 2.4 + u_sim_time * 2.1) * cos(frag_world.z * 2.1 - u_sim_time * 1.7) * 0.10;

    vec3 base_n = normalize(mix(sphere_n, up_view, pool_coalesce * 0.66));
    vec3 liquid_n = normalize(base_n + vec3(w_x + w_crest, w_y, 0.0) * (0.55 + 0.45 * v_custom.g));

    // Orthographic-safe scene depth reconstruction via INV_PROJECTION_MATRIX
    float raw_depth = texture(depth_tex, SCREEN_UV).r;
    vec4 scene_view = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
    scene_view.xyz /= max(abs(scene_view.w), 1e-5) * sign(scene_view.w + 1e-7);
    float scene_thickness = clamp(VERTEX.z - scene_view.z, 0.0, 8.0);

    // Rich Beer-Lambert optical thickness combining scene depth, metaball chord & PBF density
    float chord = nz * max(v_particle_scale, 0.55);
    float optical_depth = (scene_thickness * 0.52 + chord * 1.15 + density_norm * 1.15) * u_absorption_scale;

    // Vivid spectral Beer-Lambert absorption (#3CC6E8 shallow -> #158DB2 mid -> #0A5E7C deep)
    // Isolated airborne spray stays luminous shallow cyan instead of dark deep-teal rings
    vec3 sigma = vec3(1.12, 0.32, 0.15);
    vec3 transmittance = exp(-sigma * optical_depth);
    float depth_t = clamp(1.0 - exp(-optical_depth * 0.65), 0.0, 1.0) * mix(0.28, 1.0, pool_coalesce);
    vec3 water_body = mix(u_shallow_color, u_mid_color, smoothstep(0.0, 0.52, depth_t));
    water_body = mix(water_body, u_deep_color, smoothstep(0.45, 1.0, depth_t));

    // Subtle dark wet-ground contact shading on pooled liquid (skip on airborne spray droplets)
    float contact_ao = mix(1.0, mix(0.76, 1.0, smoothstep(-0.55, 0.45, sphere_n.y)), pool_coalesce);
    float ground_damp = mix(0.88, 1.0, clamp(v_world_pos.y * 0.85, 0.0, 1.0));
    water_body *= contact_ao * ground_damp;

    // Screen-space refraction of submerged concrete slab, bridge piers & debris
    vec3 body_col = water_body;
    if (u_enable_refraction > 0.5) {
        vec2 refract_offset = liquid_n.xy * u_refraction_strength * (0.45 + 0.55 * nz) * life;
        vec2 refract_uv = clamp(SCREEN_UV + refract_offset, vec2(0.002), vec2(0.998));
        vec3 bg_sample = texture(screen_tex, refract_uv).rgb;

        // Ultra-tier sunlit caustics shimmer on shallow submerged floors
        if (u_enable_caustics > 0.5) {
            float caust = caustic_pattern(frag_world.xz, u_sim_time);
            float shallow_mask = exp(-optical_depth * 0.55) * clamp(scene_thickness * 1.2, 0.0, 1.0);
            bg_sample += vec3(0.24, 0.34, 0.38) * caust * shallow_mask;
        }

        vec3 absorbed_bg = bg_sample * transmittance * 0.90;
        float scatter = clamp(0.40 + (1.0 - transmittance.g) * 0.54, 0.40, 0.90);
        body_col = mix(absorbed_bg, water_body, scatter);
    }

    // Direct studio sun diffuse + crisp subsurface cyan scatter on thin rushing crests
    vec3 sun_dir_view = normalize((VIEW_MATRIX * vec4(normalize(vec3(0.58, 0.72, 0.38)), 0.0)).xyz);
    float ndotl = clamp(dot(liquid_n, sun_dir_view), 0.0, 1.0);
    vec3 lit_body = body_col * (0.82 + 0.40 * ndotl);

    // Sunlit subsurface cyan glow through thin splashing arcs & ripples
    float sss = pow(clamp(dot(VIEW, -sun_dir_view + liquid_n * 0.55), 0.0, 1.0), 2.8) * (1.0 - depth_t * 0.55);
    lit_body += u_shallow_color * sss * 0.34;

    // Crisp Fresnel studio sky reflection on wave facets (suppressed on outer disc rim)
    float ndotv = clamp(dot(liquid_n, VIEW), 0.0, 1.0);
    float core_mask = 1.0 - smoothstep(0.32, 0.96, r2);
    float fresnel = (0.06 + 0.94 * pow(1.0 - ndotv, 3.6)) * mix(0.35, 1.0, core_mask);
    vec3 world_ref = mat3(INV_VIEW_MATRIX) * reflect(-VIEW, liquid_n);
    float sky_grad = clamp(world_ref.y * 0.72 + 0.28, 0.0, 1.0);
    vec3 sky_refl = mix(u_sky_horizon, u_sky_zenith, sky_grad);

    vec3 liquid_col = mix(lit_body, sky_refl, clamp(fresnel * 0.64 * mix(0.55, 1.0, pool_coalesce), 0.0, 0.66));

    // Crisp studio sun specular glints on pooled ripples & upper droplet crescents
    vec3 half_vec = normalize(sun_dir_view + VIEW);
    float ndoth = clamp(dot(liquid_n, half_vec), 0.0, 1.0);
    float spec_tight = pow(ndoth, 110.0) * 1.45;
    float spec_sheen = pow(ndoth, 24.0) * 0.28;
    liquid_col += vec3(0.98, 0.995, 1.0) * (spec_tight + spec_sheen) * core_mask * mix(0.45, 1.0, pool_coalesce) * life;

    // World-space coherent aerated white foam crests on turbulent jets, splashes & rushing fronts
    float foam_mask = 0.0;
    if (u_enable_foam > 0.5) {
        float bubble_noise = fbm2(frag_world.xz * 2.8 + vec2(u_sim_time * 1.2, -u_sim_time * 0.9));
        float vel_foam = clamp(v_custom.r * u_foam_intensity + v_custom.g * 0.36, 0.0, 1.0);
        float crest_signal = vel_foam + (bubble_noise - 0.40) * 0.48 + w_crest * 0.65;
        foam_mask = clamp(smoothstep(0.32, 0.78, crest_signal) * smoothstep(0.12, 0.50, vel_foam) * 1.20, 0.0, 0.95);
    }

    vec3 final_col = mix(liquid_col, u_foam_color * (0.92 + 0.14 * ndotl), foam_mask);

    // Smooth misty whitening during Hold-Ctrl+Z rewind evaporation (life: 1 -> 0)
    float evap_mist = 1.0 - smoothstep(0.0, 0.85, life);
    final_col = mix(final_col, vec3(0.88, 0.95, 0.99), evap_mist * 0.78);

    // Smooth metaball radial falloff; isolated spray stays airy & soft while dense pools are richly opaque
    float feather_inner = clamp(0.46 - 0.14 * u_blur_softness, 0.16, 0.42);
    float edge_feather = smoothstep(1.0, feather_inner, r2);
    float density_alpha = mix(0.52, 0.94, pool_coalesce);
    float base_alpha = clamp(mix(density_alpha * 0.88, 0.96, depth_t) + foam_mask * 0.18, 0.0, 0.97);

    ALBEDO = final_col;
    ALPHA = edge_feather * base_alpha * smoothstep(0.0, 0.92, life);
}
