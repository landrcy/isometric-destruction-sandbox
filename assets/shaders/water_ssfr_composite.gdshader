shader_type spatial;
render_mode unshaded, blend_mix, depth_draw_never, depth_test_disabled, cull_disabled;

// Engine 2 SSFR Pass 3: Full-Screen Physically Based Continuous Liquid Composite Shader
// Reconstructs glass-smooth 3D world normals from bilateral-smoothed fluid depth (ZERO bubbles!),
// occludes pixel-accurately behind walls/pillars/shards via scene DEPTH_TEXTURE, and renders:
//   - Works identically in BOTH Telephoto Perspective (16 deg) AND True Orthographic cameras!
//   - True screen-space refraction (with foreground-bleed rejection)
//   - Beer-Lambert spectral absorption driven by accumulated additive fluid thickness
//   - Sharp Schlick Fresnel sky/studio reflections (adapting to Daylight / Golden Hour / Dark Holodeck)
//   - Crisp dual-lobe directional sun specular highlights
//   - Velocity + surface-curvature white foam crests & shoreline lacing
//   - Ultra-tier animated sunlit shallow caustics
//   - Smooth 0.5s rewind evaporation mist fade

global uniform float u_sim_time;
global uniform vec3 u_wind_vec;

uniform sampler2D screen_tex : hint_screen_texture, repeat_disable, filter_linear_mipmap;
uniform sampler2D depth_tex : hint_depth_texture, repeat_disable, filter_nearest;

uniform sampler2D u_fluid_depth_tex : filter_nearest, repeat_disable;
uniform sampler2D u_fluid_thick_tex : filter_linear, repeat_disable;

uniform float u_depth_min = 60.0;
uniform float u_depth_range = 120.0;
uniform float u_evap_alpha : hint_range(0.0, 1.0) = 1.0;

// Mood-synced studio sun & sky dome uniforms (updated live by GpuWaterEngine)
uniform vec3 u_sun_dir = vec3(0.45, 0.72, 0.52);
uniform vec3 u_sun_color : source_color = vec3(1.0, 0.97, 0.92);
uniform float u_sun_energy = 1.65;
uniform vec3 u_sky_zenith : source_color = vec3(0.36, 0.58, 0.86);
uniform vec3 u_sky_horizon : source_color = vec3(0.84, 0.90, 0.96);
uniform vec3 u_ambient_color : source_color = vec3(0.76, 0.84, 0.92);
uniform float u_ambient_energy = 0.44;
uniform float u_holodeck_mode = 0.0; // 1.0 in Dark Holodeck for vivid luminous cyan rim

// Optical Beer-Lambert palette calibrated for Godot 4 AgX filmic tonemapping (sRGB source_color)
uniform vec3 u_deep_color : source_color = vec3(0.065, 0.450, 0.610);     // Deep ocean cerulean-teal (#10739C)
uniform vec3 u_mid_color : source_color = vec3(0.145, 0.680, 0.820);      // Rich Houdini turquoise (#25ADD1)
uniform vec3 u_shallow_color : source_color = vec3(0.460, 0.890, 0.965);  // Crystal shallow aqua (#75E3F6)
uniform vec3 u_foam_color : source_color = vec3(0.965, 0.988, 1.000);

uniform float u_refraction_strength : hint_range(0.0, 0.08) = 0.032;
uniform float u_absorption_scale : hint_range(0.1, 4.0) = 1.05;
uniform float u_foam_intensity : hint_range(0.0, 2.0) = 1.15;

uniform float u_enable_refraction : hint_range(0.0, 1.0) = 1.0;
uniform float u_enable_foam : hint_range(0.0, 1.0) = 1.0;
uniform float u_enable_caustics : hint_range(0.0, 1.0) = 0.0;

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
    float v = value_noise(p) * 0.62;
    v += value_noise(p * 2.17 + vec2(7.3, 4.1)) * 0.38;
    return v;
}

float caustic_pattern(vec2 uv, float t) {
    vec2 p1 = uv * 2.1 + vec2(t * 0.52, -t * 0.40);
    vec2 p2 = uv * 2.7 + vec2(-t * 0.46, t * 0.60);
    float n1 = sin(p1.x + sin(p1.y * 1.4)) * cos(p1.y + cos(p1.x * 1.3));
    float n2 = sin(p2.y - cos(p2.x * 1.5)) * cos(p2.x + sin(p2.y * 1.2));
    return pow(clamp(0.5 + 0.5 * (n1 * n2), 0.0, 1.0), 3.6);
}

float decode_fluid_depth(vec2 rg) {
    float d_norm = rg.x + rg.y * (1.0 / 256.0);
    return u_depth_min + d_norm * u_depth_range;
}

// Reconstructs view-space XYZ from screen UV + hardware depth (exact for Perspective AND Orthographic!)
vec3 reconstruct_scene_view(vec2 uv, float raw_depth, mat4 inv_proj) {
    vec4 v = inv_proj * vec4(uv * 2.0 - 1.0, raw_depth, 1.0);
    float w_safe = max(abs(v.w), 1e-5) * sign(v.w + 1e-7);
    return v.xyz / w_safe;
}

// Reconstructs view-space XYZ from screen UV + positive linear depth lin_z (exact for Perspective AND Orthographic!)
vec3 view_pos_from_lin_z(vec2 uv, float lin_z, mat4 proj, mat4 inv_proj) {
    vec4 p = inv_proj * vec4(uv * 2.0 - 1.0, 0.5, 1.0);
    if (proj[3][3] > 0.5) {
        // True Orthographic projection: X, Y independent of Z
        return vec3(p.x, p.y, -lin_z);
    } else {
        // Perspective projection (Telephoto Isometric 16 deg): scale view ray to z = -lin_z
        vec3 ray = p.xyz / max(abs(p.w), 1e-5) * sign(p.w + 1e-7);
        return ray * (lin_z / max(-ray.z, 1e-4));
    }
}

void vertex() {
    // Full-screen clip-space quad (2x2 QuadMesh covers [-1, 1] x [-1, 1])
    POSITION = vec4(VERTEX.xy, 0.5, 1.0);
}

void fragment() {
    if (u_evap_alpha <= 0.01) {
        discard;
    }

    ivec2 depth_size = textureSize(u_fluid_depth_tex, 0);
    ivec2 px = clamp(ivec2(floor(SCREEN_UV * vec2(depth_size))), ivec2(0), depth_size - ivec2(1));
    vec4 center_tex = texelFetch(u_fluid_depth_tex, px, 0);

    // Fast discard for non-fluid pixels
    if (center_tex.a < 0.5) {
        discard;
    }

    float fluid_z = decode_fluid_depth(center_tex.rg);

    // Exact scene opaque depth occlusion check with +0.12m surface bias so thin pools on concrete slabs
    // & bridge decks never z-fight/clip while walls, pillars & girders occlude water cleanly!
    float scene_raw = texture(depth_tex, SCREEN_UV).r;
    vec3 scene_view = reconstruct_scene_view(SCREEN_UV, scene_raw, INV_PROJECTION_MATRIX);
    float scene_z = -scene_view.z;

    if (fluid_z > scene_z + 0.12) {
        discard;
    }

    // Reconstruct glass-smooth 3D view-space position & surface normal via bilateral-smoothed depth gradients
    vec2 inv_size = 1.0 / vec2(depth_size);
    vec2 uv_c = (vec2(px) + 0.5) * inv_size;
    vec3 pos_c = view_pos_from_lin_z(uv_c, fluid_z, PROJECTION_MATRIX, INV_PROJECTION_MATRIX);

    ivec2 px_l = clamp(px + ivec2(-1, 0), ivec2(0), depth_size - ivec2(1));
    ivec2 px_r = clamp(px + ivec2( 1, 0), ivec2(0), depth_size - ivec2(1));
    ivec2 px_u = clamp(px + ivec2( 0,-1), ivec2(0), depth_size - ivec2(1));
    ivec2 px_d = clamp(px + ivec2( 0, 1), ivec2(0), depth_size - ivec2(1));

    vec4 t_l = texelFetch(u_fluid_depth_tex, px_l, 0);
    vec4 t_r = texelFetch(u_fluid_depth_tex, px_r, 0);
    vec4 t_u = texelFetch(u_fluid_depth_tex, px_u, 0);
    vec4 t_d = texelFetch(u_fluid_depth_tex, px_d, 0);

    float z_l = (t_l.a > 0.5) ? decode_fluid_depth(t_l.rg) : fluid_z;
    float z_r = (t_r.a > 0.5) ? decode_fluid_depth(t_r.rg) : fluid_z;
    float z_u = (t_u.a > 0.5) ? decode_fluid_depth(t_u.rg) : fluid_z;
    float z_d = (t_d.a > 0.5) ? decode_fluid_depth(t_d.rg) : fluid_z;

    vec3 pos_l = view_pos_from_lin_z((vec2(px_l) + 0.5) * inv_size, z_l, PROJECTION_MATRIX, INV_PROJECTION_MATRIX);
    vec3 pos_r = view_pos_from_lin_z((vec2(px_r) + 0.5) * inv_size, z_r, PROJECTION_MATRIX, INV_PROJECTION_MATRIX);
    vec3 pos_u = view_pos_from_lin_z((vec2(px_u) + 0.5) * inv_size, z_u, PROJECTION_MATRIX, INV_PROJECTION_MATRIX);
    vec3 pos_d = view_pos_from_lin_z((vec2(px_d) + 0.5) * inv_size, z_d, PROJECTION_MATRIX, INV_PROJECTION_MATRIX);

    // Minimum-difference one-sided derivatives avoid black silhouettes along depth discontinuities
    bool use_r = (t_r.a > 0.5) && ((t_l.a < 0.5) || (abs(z_r - fluid_z) < abs(fluid_z - z_l)));
    bool use_d = (t_d.a > 0.5) && ((t_u.a < 0.5) || (abs(z_d - fluid_z) < abs(fluid_z - z_u)));

    vec3 ddx = use_r ? (pos_r - pos_c) : (pos_c - pos_l);
    vec3 ddy = use_d ? (pos_d - pos_c) : (pos_c - pos_u);

    // Vulkan SCREEN_UV: +u is +X view (right), +v is -Y view (down) -> cross(ddy, ddx) points +Z (toward camera)
    vec3 raw_n_view = cross(ddy, ddx);
    float n_len = length(raw_n_view);
    vec3 normal_view = (n_len > 1e-6) ? (raw_n_view / n_len) : vec3(0.0, 0.0, 1.0);
    if (normal_view.z < 0.0) {
        normal_view = -normal_view;
    }

    vec3 world_pos = (INV_VIEW_MATRIX * vec4(pos_c, 1.0)).xyz;
    vec3 normal_world = normalize(mat3(INV_VIEW_MATRIX) * normal_view);

    // Sample accumulated optical thickness, velocity foam, and flow speed
    vec3 thick_rgb = texture(u_fluid_thick_tex, SCREEN_UV).rgb;
    float thickness = max(thick_rgb.r, 0.0);
    if (thickness < 0.10) {
        // Hard-cull tiny isolated low-thickness airborne spray dots so zero stray circles appear
        discard;
    }
    float accum_foam = clamp(thick_rgb.g / max(thickness * 1.15, 0.20), 0.0, 1.2);
    float accum_speed = clamp(thick_rgb.b / max(thickness, 0.18), 0.0, 1.0);

    // Dual-octave animated capillary wave micro-ripples in world space for living glossy water detail
    vec2 wind_flow = u_wind_vec.xz * 0.06 * u_sim_time;
    vec2 rip_uv1 = world_pos.xz * 1.65 + vec2(u_sim_time * 0.85, -u_sim_time * 0.68) + wind_flow;
    vec2 rip_uv2 = world_pos.xz * 4.10 + vec2(-u_sim_time * 1.35, u_sim_time * 1.12);
    float rx = (fbm2(rip_uv1) - 0.5) * 0.24 + (value_noise(rip_uv2) - 0.5) * 0.11;
    float rz = (fbm2(rip_uv1 + vec2(17.1, 11.4)) - 0.5) * 0.24 + (value_noise(rip_uv2 + vec2(9.3, 21.7)) - 0.5) * 0.11;
    float rip_amp = 0.72 + 0.58 * accum_speed;
    normal_world = normalize(normal_world + vec3(rx, 0.0, rz) * rip_amp);
    normal_view = normalize(mat3(VIEW_MATRIX) * normal_world);
    if (normal_view.z < 0.0) {
        normal_view.z = abs(normal_view.z);
        normal_view = normalize(normal_view);
    }

    // Exact view vector for BOTH Orthographic (constant +Z) and Perspective (normalize(-pos_c))
    vec3 view_dir = (PROJECTION_MATRIX[3][3] > 0.5)
        ? vec3(0.0, 0.0, 1.0)
        : normalize(-pos_c);
    vec3 world_view = normalize(mat3(INV_VIEW_MATRIX) * view_dir);

    // Optical fluid depth combining additive volume thickness + submerged column height above concrete
    float submerged_depth = clamp(scene_z - fluid_z + 0.10, 0.0, 6.0);
    float optical_depth = (thickness * 0.78 + submerged_depth * 0.44) * u_absorption_scale;

    // Beer-Lambert exponential spectral attenuation (red absorbs fastest -> crystal aqua to vibrant ocean cerulean)
    vec3 sigma = vec3(1.18, 0.26, 0.11);
    vec3 transmittance = exp(-sigma * optical_depth);
    float depth_t = clamp(1.0 - exp(-optical_depth * 0.62), 0.0, 1.0);

    vec3 sun_dir_w = normalize(u_sun_dir);
    float ndotl = clamp(dot(normal_world, sun_dir_w), 0.0, 1.0);
    vec3 light_scale = u_ambient_color * (u_ambient_energy * 1.50) + u_sun_color * (u_sun_energy * (0.34 + 0.60 * ndotl));

    vec3 water_scatter = mix(u_shallow_color, u_mid_color, smoothstep(0.0, 0.46, depth_t));
    water_scatter = mix(water_scatter, u_deep_color, smoothstep(0.36, 1.0, depth_t));
    water_scatter *= clamp(light_scale, vec3(0.40), vec3(1.75));

    // Luminous subsurface turquoise scatter where sunlight penetrates curved crests & pouring arcs
    float sss = pow(clamp(dot(world_view, -sun_dir_w + normal_world * 0.50), 0.0, 1.0), 2.6)
              * (1.0 - depth_t * 0.45) * u_sun_energy * 0.38;
    water_scatter += u_shallow_color * u_sun_color * sss;

    // Crisp Schlick Fresnel reflection angle (needed for both grazing refraction damping & sky reflection)
    float ndotv = clamp(dot(normal_view, view_dir), 0.0, 1.0);

    // True Screen-Space Refraction with foreground occluder bleed & grazing-lip streak protection
    vec3 refracted_col = water_scatter;
    if (u_enable_refraction > 0.5) {
        float lip_damp = smoothstep(0.08, 0.40, ndotv);
        float refract_mag = (u_refraction_strength * 1.50) * clamp(thickness * 0.55 + 0.25, 0.25, 1.0) * lip_damp * u_evap_alpha;
        vec2 refract_uv = clamp(SCREEN_UV + normal_view.xy * refract_mag, vec2(0.002), vec2(0.998));

        // Reject refraction sample if it lands on a foreground pillar/wall closer than the water!
        float ref_raw = texture(depth_tex, refract_uv).r;
        float ref_scene_z = -reconstruct_scene_view(refract_uv, ref_raw, INV_PROJECTION_MATRIX).z;
        if (ref_scene_z < fluid_z - 0.14) {
            refract_uv = SCREEN_UV;
        }

        vec3 bg_col = texture(screen_tex, refract_uv).rgb;

        // Sunlit underwater caustics dancing across shallow submerged concrete & bridge piers
        float caust_strength = (u_enable_caustics > 0.5) ? 0.65 : 0.26;
        float caust = caustic_pattern(world_pos.xz + normal_world.xz * 0.45, u_sim_time);
        float shallow_mask = exp(-optical_depth * 0.42) * clamp(submerged_depth * 1.4 + 0.18, 0.0, 1.0);
        bg_col += u_sun_color * vec3(0.32, 0.54, 0.64) * caust * shallow_mask * u_sun_energy * caust_strength;

        // Beer-Lambert absorption tints refracted concrete/bricks vibrantly while showing submerged structure clearly
        vec3 absorbed_bg = bg_col * mix(vec3(0.78, 0.94, 1.0), transmittance, 0.92);
        float scatter_blend = clamp(0.28 + (1.0 - transmittance.r) * 0.52, 0.28, 0.82);
        refracted_col = mix(absorbed_bg, water_scatter, scatter_blend);
    }

    // Crisp Schlick Fresnel reflection (water IOR = 1.333 -> F0 = 0.03) reflecting sky dome & studio horizon
    float fresnel = 0.03 + 0.97 * pow(1.0 - ndotv, 4.0);
    vec3 refl_w = reflect(-world_view, normal_world);
    float sky_t = clamp(refl_w.y * 0.85 + 0.15, 0.0, 1.0);
    vec3 sky_refl = mix(u_sky_horizon, u_sky_zenith, sky_t);
    float horizon_band = exp(-abs(refl_w.y - 0.14) * 7.5) * 0.30;
    sky_refl += u_sun_color * horizon_band * (0.40 + 0.38 * u_sun_energy);
    sky_refl += vec3(0.14, 0.86, 1.0) * (u_holodeck_mode * (0.26 + 0.44 * fresnel));

    vec3 liquid_col = mix(refracted_col, sky_refl, clamp(fresnel * 0.78 + 0.04, 0.0, 0.84));

    // Razor-sharp dual-lobe directional sun specular highlight (unmistakable glossy liquid sparkle!)
    vec3 half_w = normalize(sun_dir_w + world_view);
    float ndoth = clamp(dot(normal_world, half_w), 0.0, 1.0);
    float spec_core = pow(ndoth, 135.0) * 3.60;
    float spec_glaze = pow(ndoth, 22.0) * 0.45;
    liquid_col += u_sun_color * (spec_core + spec_glaze) * u_sun_energy * u_evap_alpha;

    // Delicate lacy white cascade foam ONLY on cohesive thick torrents/splashes (strictly suppressed on thin strays)
    float foam_mask = 0.0;
    float foam_thick_gate = smoothstep(0.18, 0.40, thickness);
    if (u_enable_foam > 0.5 && foam_thick_gate > 0.01) {
        float laplacian = clamp(((z_l + z_r + z_u + z_d) * 0.25 - fluid_z) * 5.8, 0.0, 1.0);
        float shore_ring = exp(-submerged_depth * 8.5) * smoothstep(0.14, 0.34, thickness) * 0.54;
        float lace_n1 = fbm2(world_pos.xz * 3.4 + vec2(u_sim_time * 0.9, -u_sim_time * 0.7));
        float lace_n2 = value_noise(world_pos.xz * 8.8 - vec2(u_sim_time * 1.5, u_sim_time * 1.1));
        float lace = clamp(lace_n1 * 0.65 + lace_n2 * 0.35, 0.0, 1.0);

        float high_energy = smoothstep(0.46, 0.92, max(center_tex.b, accum_foam) * u_foam_intensity);
        float speed_spray = smoothstep(0.38, 0.88, accum_speed) * 0.62;
        float raw_foam = max(high_energy * 0.78 + speed_spray * 0.46 + laplacian * 0.58, shore_ring);
        foam_mask = clamp(smoothstep(0.42, 0.84, raw_foam * (0.54 + 0.86 * lace)) * foam_thick_gate, 0.0, 0.84);
    }

    vec3 lit_foam = u_foam_color * clamp(u_ambient_color * (u_ambient_energy * 1.25) + u_sun_color * (0.50 + 0.52 * ndotl) * min(u_sun_energy, 1.35), vec3(0.50), vec3(1.38));
    vec3 final_col = mix(liquid_col, lit_foam, foam_mask);

    // Smooth misty whitening during Hold-Ctrl+Z rewind evaporation
    float evap_mist = 1.0 - smoothstep(0.0, 0.88, u_evap_alpha);
    final_col = mix(final_col, mix(u_sky_horizon, vec3(0.92, 0.96, 1.0), 0.5), evap_mist * 0.72);

    // Strict thickness gating (smoothstep(0.11, 0.28, thickness)) erases isolated stray dots completely
    // while keeping cohesive turquoise-cerulean liquid pools, bridge torrents & spillovers razor-crisp!
    float edge_soft = smoothstep(0.0, 0.14, scene_z - fluid_z + 0.12);
    float thick_alpha = smoothstep(0.11, 0.28, thickness);
    float final_alpha = clamp(thick_alpha * mix(0.95, 0.98, foam_mask) * edge_soft * smoothstep(0.0, 0.95, u_evap_alpha), 0.0, 0.98);

    ALBEDO = final_col;
    ALPHA = final_alpha;
}
