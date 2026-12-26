shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, unshaded, shadows_disabled;

global uniform float u_sim_time;
global uniform float u_slice_y;

uniform sampler2D screen_texture : hint_screen_texture, repeat_disable, filter_linear_mipmap;
uniform sampler2D depth_texture : hint_depth_texture, repeat_disable, filter_nearest;

// Per-shockwave instance parameters (single shared ShaderMaterial across pooled domes)
instance uniform float u_progress = 0.25; // 0.0 -> 1.0 over ~0.58s
instance uniform float u_strength = 1.0;
instance uniform float u_seed = 0.0;

uniform float u_refract_amount : hint_range(0.0, 0.08) = 0.036;

varying vec3 v_world_pos;
varying vec3 v_local_pos;

float hash31(vec3 p) {
    p = fract(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float noise3d(vec3 x) {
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
    return mix(mix(nx00, nx10, u.y), mix(nx01, nx11, u.y), u.z);
}

void vertex() {
    v_local_pos = VERTEX;
    v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
    // Clip hemisphere cleanly flush with ground slab and honor Y-slice
    if (v_world_pos.y < -0.04 || v_world_pos.y > u_slice_y + 2.5) {
        discard;
    }

    float prog = clamp(u_progress, 0.0, 1.0);
    if (prog >= 0.995) {
        discard;
    }

    float env = smoothstep(0.0, 0.04, prog) * pow(1.0 - prog, 1.35) * clamp(u_strength, 0.45, 2.0);
    if (env <= 0.005) {
        discard;
    }

    // View-space Fresnel: 96% crystal-clear interior, razor-thin supersonic Mach shell rim ONLY!
    vec3 n_view = normalize(NORMAL);
    vec3 v_view = normalize(VIEW);
    float ndotv = clamp(abs(dot(n_view, v_view)), 0.0, 1.0);
    float rim_factor = 1.0 - ndotv;

    // Ultra-sharp Mach condensation rim (pow 5.5) + narrow optical refraction lens band just inside it
    float mach_rim = pow(rim_factor, 5.5);
    float lens_band = pow(rim_factor, 3.6);

    float turb = noise3d(v_local_pos * 6.0 + vec3(u_seed * 17.0, -u_sim_time * 10.0, prog * 7.0));
    float ripple = 0.78 + 0.22 * sin(rim_factor * 32.0 - prog * 20.0 + turb * 4.0);

    // Tight Mach-stem ground & wall intersection shock ring (0.55m crisp line, zero wide fog!)
    float raw_depth = texture(depth_texture, SCREEN_UV).r;
    vec4 scene_view = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
    float inv_w = abs(scene_view.w) > 0.00001 ? (1.0 / scene_view.w) : 1.0;
    scene_view.xyz *= inv_w;
    float depth_diff = max(0.0, VERTEX.z - scene_view.z);
    float contact_ring = (1.0 - smoothstep(0.0, 0.58, depth_diff)) * (0.72 + 0.28 * turb);

    // Discard completely inside crystal-clear dome center (zero milky snowglobe fog!)
    float shell_mask = max(lens_band * 0.95, contact_ring * 0.85) * env;
    if (shell_mask <= 0.025) {
        discard;
    }

    // Pure optical screen-space air refraction concentrated along the advancing shock wave shell
    vec2 distort_dir = n_view.xy + vec2((turb - 0.5) * 0.18);
    vec2 refracted_uv = clamp(SCREEN_UV + distort_dir * (u_refract_amount * shell_mask * ripple), vec2(0.002), vec2(0.998));
    vec3 refracted_bg = texture(screen_texture, refracted_uv).rgb;

    // Subtle chromatic pressure dispersion strictly at the supersonic rim
    vec2 chroma_off = distort_dir * (u_refract_amount * 0.30 * mach_rim * env);
    float r_ch = texture(screen_texture, clamp(refracted_uv + chroma_off, vec2(0.002), vec2(0.998))).r;
    float b_ch = texture(screen_texture, clamp(refracted_uv - chroma_off, vec2(0.002), vec2(0.998))).b;
    vec3 optical_bg = vec3(mix(refracted_bg.r, r_ch, 0.60), refracted_bg.g, mix(refracted_bg.b, b_ch, 0.60));

    // Crisp razor-thin white vapor condensation rim (Wilson Mach shell) + brief warm blast glint
    float early_glint = pow(max(0.0, 1.0 - prog * 2.4), 1.8);
    vec3 mach_white = vec3(1.85, 2.00, 2.25) * (mach_rim * 1.45 + contact_ring * 0.85) * ripple * env;
    vec3 warm_glint = vec3(2.80, 1.10, 0.22) * (mach_rim * 0.55 + contact_ring * 0.50) * early_glint;

    ALBEDO = optical_bg + mach_white + warm_glint;
    ALPHA = clamp(max(lens_band * 0.85, contact_ring * 0.78) * env, 0.0, 0.92);
}
