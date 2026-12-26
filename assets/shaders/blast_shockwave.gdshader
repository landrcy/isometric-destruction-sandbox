shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, unshaded, shadows_disabled;

global uniform float u_sim_time;
global uniform float u_slice_y;

uniform sampler2D screen_texture : hint_screen_texture, repeat_disable, filter_linear_mipmap;
uniform sampler2D depth_texture : hint_depth_texture, repeat_disable, filter_nearest;

// Per-shockwave instance parameters (single shared ShaderMaterial across pooled domes)
instance uniform float u_progress = 0.25; // 0.0 -> 1.0 over ~0.42s
instance uniform float u_strength = 1.0;
instance uniform float u_seed = 0.0;

uniform float u_refract_amount : hint_range(0.0, 0.12) = 0.052;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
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
    v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}

void fragment() {
    // Clip hemisphere cleanly flush with ground slab and honor Y-slice
    if (v_world_pos.y < -0.05 || v_world_pos.y > u_slice_y + 2.5) {
        discard;
    }

    float prog = clamp(u_progress, 0.0, 1.0);
    if (prog >= 0.995) {
        discard;
    }

    // Smooth rapid-punch fade envelope
    float env = smoothstep(0.0, 0.04, prog) * pow(1.0 - prog, 1.20) * clamp(u_strength, 0.45, 2.2);
    if (env <= 0.005) {
        discard;
    }

    // View-space Fresnel rim + animated acoustic compression ripples
    vec3 n_view = normalize(NORMAL);
    vec3 v_view = normalize(VIEW);
    float ndotv = clamp(abs(dot(n_view, v_view)), 0.0, 1.0);
    float fresnel_broad = pow(1.0 - ndotv, 1.45);
    float fresnel_sharp = pow(1.0 - ndotv, 3.10);

    float turb = noise3d(v_local_pos * 5.2 + vec3(u_seed * 17.0, -u_sim_time * 9.0, prog * 6.0));
    float ripple = 0.72 + 0.28 * sin((1.0 - ndotv) * 26.0 - prog * 18.0 + turb * 4.5);

    // Scene depth reconstruction for Mach-stem ground & wall contact pressure ring!
    float raw_depth = texture(depth_texture, SCREEN_UV).r;
    vec4 scene_view = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
    float inv_w = abs(scene_view.w) > 0.00001 ? (1.0 / scene_view.w) : 1.0;
    scene_view.xyz *= inv_w;
    float depth_diff = max(0.0, VERTEX.z - scene_view.z);
    float contact_ring = (1.0 - smoothstep(0.0, 1.65, depth_diff)) * (0.65 + 0.35 * turb);

    // True Screen-Space Air Refraction: visibly bends concrete grid lines, buildings & shards behind the dome!
    vec2 distort_dir = n_view.xy + vec2((turb - 0.5) * 0.28);
    float refract_mask = clamp(fresnel_broad * 1.25 + contact_ring * 0.65, 0.0, 1.4) * env;
    vec2 refracted_uv = clamp(SCREEN_UV + distort_dir * (u_refract_amount * refract_mask * ripple), vec2(0.002), vec2(0.998));
    vec3 refracted_scene = texture(screen_texture, refracted_uv).rgb;

    // Chromatic pressure-wave dispersion right on the supersonic rim
    vec2 chroma_off = distort_dir * (u_refract_amount * 0.28 * fresnel_sharp * env);
    float r_ch = texture(screen_texture, clamp(refracted_uv + chroma_off, vec2(0.002), vec2(0.998))).r;
    float b_ch = texture(screen_texture, clamp(refracted_uv - chroma_off, vec2(0.002), vec2(0.998))).b;
    vec3 distorted_bg = vec3(mix(refracted_scene.r, r_ch, 0.65), refracted_scene.g, mix(refracted_scene.b, b_ch, 0.65));

    // Subtle dark-cool supersonic compression trough immediately inside the bright condensation rim (reads crisp on bright concrete!)
    float inner_trough = smoothstep(0.18, 0.42, 1.0 - ndotv) * (1.0 - smoothstep(0.58, 0.85, 1.0 - ndotv));
    distorted_bg *= (1.0 - 0.18 * inner_trough * env);

    // Supersonic white condensation shell (Wilson cloud) + early golden blast core reflection
    float early_flash = pow(max(0.0, 1.0 - prog * 1.85), 1.6);
    vec3 condensation_col = vec3(2.20, 2.38, 2.65) * (fresnel_sharp * 1.55 + contact_ring * 1.30) * ripple * env;
    vec3 warm_rim = vec3(4.20, 1.55, 0.28) * (fresnel_broad * 0.78 + contact_ring * 0.72) * early_flash;

    // Composite refracted air seamlessly with supersonic condensation rim
    float refract_alpha = clamp((fresnel_broad * 0.88 + contact_ring * 0.82) * env, 0.0, 0.95);
    vec3 final_col = distorted_bg + condensation_col + warm_rim;

    ALBEDO = final_col;
    ALPHA = refract_alpha;
}
