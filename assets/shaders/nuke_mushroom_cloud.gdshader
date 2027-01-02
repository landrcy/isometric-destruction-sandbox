shader_type spatial;
render_mode unshaded, blend_mix, depth_draw_opaque, cull_back;

// Photorealistic boiling volumetric pyroclastic nuclear mushroom cloud shader:
// - 3D scrolling FBM vertex displacement creates organic cauliflower billows
// - Toroidal / vertical convection flow rolls lobes realistically over time
// - Internal blackbody nuclear incandescence glows fiercely through deep dark smoke crevices
// - Warm daylight sun-lit cauliflower tops + deep charcoal/ash underside self-shadowing
// - Noise-feathered Fresnel silhouette eliminates hard sphere outlines

uniform float time_sec = 0.0;
uniform float seed_offset = 0.0;
uniform float displace_amp = 0.32;
uniform float noise_scale = 2.1;
uniform float scroll_speed = 0.85;
uniform vec3 flow_dir = vec3(0.0, 1.0, 0.0);

uniform float incandescence = 1.0;        // 1.0 = blinding fireball core, 0.0 = cooled ash/cumulus smoke
uniform float opacity = 0.96;             // Overall fade in/out
uniform vec3 smoke_lit_color : source_color = vec3(0.92, 0.87, 0.81);
uniform vec3 smoke_shadow_color : source_color = vec3(0.16, 0.14, 0.13);
uniform vec3 fire_hot_color : source_color = vec3(1.0, 0.94, 0.72);
uniform vec3 fire_mid_color : source_color = vec3(1.0, 0.40, 0.05);
uniform vec3 fire_deep_color : source_color = vec3(0.58, 0.07, 0.01);
uniform vec3 sun_dir = vec3(0.52, 0.76, 0.39);
uniform float underside_glow_bias = 0.45; // Underside of mushroom cap glows hotter from stem fire

varying vec3 v_local_pos;
varying vec3 v_world_normal;
varying float v_billow;

float hash31(vec3 p) {
    p = fract(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float noise3d(vec3 x) {
    vec3 i = floor(x);
    vec3 f = fract(x);
    f = f * f * (3.0 - 2.0 * f);

    float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
    float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
    float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
    float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
    float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
    float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
    float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
    float n111 = hash31(i + vec3(1.0, 1.0, 1.0));

    float nx00 = mix(n000, n100, f.x);
    float nx10 = mix(n010, n110, f.x);
    float nx01 = mix(n001, n101, f.x);
    float nx11 = mix(n011, n111, f.x);

    float nxy0 = mix(nx00, nx10, f.y);
    float nxy1 = mix(nx01, nx11, f.y);

    return mix(nxy0, nxy1, f.z);
}

float fbm3(vec3 p) {
    // Fast 2-octave cauliflower billow (lighter GPU cost while keeping bold pyroclastic silhouette)
    float v = 0.62 * noise3d(p);
    v += 0.38 * noise3d(p * 2.07 + vec3(13.7, -9.4, 7.1));
    return v;
}

void vertex() {
    vec3 p = VERTEX * noise_scale + vec3(seed_offset, seed_offset * 1.37, -seed_offset * 0.83);
    vec3 advect = p - flow_dir * (time_sec * scroll_speed);
    float n = fbm3(advect);
    // Sharp cauliflower lobes: push peaks strongly outward, pinch valleys inward
    float billow = smoothstep(0.18, 0.88, n);
    VERTEX += NORMAL * ((billow - 0.35) * displace_amp);
    v_local_pos = VERTEX;
    v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
    v_billow = billow;
}

void fragment() {
    vec3 p = v_local_pos * (noise_scale * 1.45) + vec3(seed_offset * 1.9, -seed_offset, seed_offset * 0.6);
    vec3 advect = p - flow_dir * (time_sec * scroll_speed * 1.15);
    float fine = fbm3(advect);
    float detail = mix(v_billow, fine, 0.55);

    // Directional sun + ambient hemisphere shading on cauliflower billows
    vec3 wn = normalize(v_world_normal);
    vec3 ldir = normalize(sun_dir);
    float ndl = dot(wn, ldir) * 0.5 + 0.5;
    float cavity = smoothstep(0.22, 0.82, detail);
    float sun_shade = clamp(ndl * 0.68 + cavity * 0.42 - 0.14, 0.0, 1.0);

    // Subtle warm sunlit rim vs deep charcoal volcanic ash folds
    vec3 smoke_col = mix(smoke_shadow_color, smoke_lit_color, sun_shade);

    // Internal nuclear blackbody fire glowing out of the deep hot cracks/crevices & underside!
    float crevice = clamp(1.0 - smoothstep(0.24, 0.72, detail), 0.0, 1.0);
    float underside = clamp(-wn.y * 0.5 + 0.5, 0.0, 1.0);
    float heat = incandescence * (0.45 + 0.75 * crevice + underside_glow_bias * underside);
    heat = clamp(heat, 0.0, 1.85);

    vec3 fire_col = mix(fire_deep_color, fire_mid_color, smoothstep(0.15, 0.75, heat));
    fire_col = mix(fire_col, fire_hot_color, smoothstep(0.68, 1.38, heat));

    // Blend opaque billowing ash with blazing internal nuclear fire
    float fire_mask = smoothstep(0.18, 0.92, heat);
    vec3 final_col = mix(smoke_col, fire_col * (1.2 + 2.4 * incandescence), fire_mask);

    // Soft noisy Fresnel silhouette feathering so billows blend organically without hard edges
    float ndv = clamp(dot(normalize(NORMAL), normalize(VIEW)), 0.0, 1.0);
    float edge = smoothstep(0.05, 0.52, ndv + (fine - 0.5) * 0.24);
    float alpha = clamp(edge * opacity, 0.0, 1.0);

    ALBEDO = final_col;
    ALPHA = alpha;
}
