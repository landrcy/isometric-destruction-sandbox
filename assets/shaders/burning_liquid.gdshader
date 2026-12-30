shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back;

global uniform float u_sim_time;
global uniform float u_slice_y;

varying vec3 v_world_pos;
varying vec4 v_color;
varying float v_heat;

void vertex() {
    v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_color = COLOR;
    v_heat = INSTANCE_CUSTOM.x;
}

void fragment() {
    if (v_world_pos.y > u_slice_y + 0.25) {
        discard;
    }

    float heat = clamp(v_heat, 0.0, 1.0);
    float ndotv = clamp(dot(normalize(NORMAL), normalize(VIEW)), 0.0, 1.0);
    float fresnel = pow(1.0 - ndotv, 2.2);

    // Sleek dark glossy wet gasoline/oil body (blends smoothly with oil slicks — NEVER pale cream pebbles!)
    vec3 dark_oil = vec3(0.018, 0.012, 0.010);
    vec3 warm_oil = vec3(0.16, 0.045, 0.008);
    vec3 wet_spec = vec3(0.22, 0.16, 0.12) * fresnel;
    vec3 base_col = mix(dark_oil, warm_oil, 0.25 + 0.45 * heat) + wet_spec;

    // Restrained deep ember-orange ignition glow (rich fiery hue under AgX, zero washed-out beige!)
    float wave = 0.86 + 0.14 * sin(u_sim_time * 8.2 + v_world_pos.x * 3.4 + v_world_pos.z * 2.9 + v_world_pos.y * 2.5);
    float glow = heat * (0.38 + 0.62 * fresnel) * wave;
    vec3 fire_emit = mix(vec3(0.55, 0.05, 0.005), vec3(1.85, 0.46, 0.025), clamp(glow, 0.0, 1.0)) * (glow * 1.18);

    // Soft feathered silhouette so overlapping droplets merge into cohesive wet liquid ribbons
    float soft_edge = smoothstep(0.04, 0.58, ndotv);

    ALBEDO = base_col * v_color.rgb;
    ROUGHNESS = 0.05;
    METALLIC = 0.18;
    SPECULAR = 0.95;
    EMISSION = fire_emit;
    ALPHA = clamp(v_color.a * (0.38 + 0.62 * soft_edge), 0.0, 0.92);
}
