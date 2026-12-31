shader_type spatial;
render_mode unshaded, blend_add, cull_disabled, depth_draw_never;

uniform vec4 core_color : source_color = vec4(1.0, 1.0, 1.0, 1.0);
uniform vec4 mid_color : source_color = vec4(0.26, 0.90, 1.0, 1.0);
uniform vec4 outer_color : source_color = vec4(0.20, 0.36, 1.0, 1.0);
uniform float intensity : hint_range(0.0, 12.0) = 4.5;
uniform float edge_power : hint_range(0.5, 8.0) = 2.8;
uniform float scroll_speed : hint_range(0.0, 20.0) = 6.5;
uniform float streak_density : hint_range(1.0, 32.0) = 12.0;
uniform float opacity_scale : hint_range(0.0, 2.0) = 1.0;

float hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

float vnoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = hash21(i);
    float b = hash21(i + vec2(1.0, 0.0));
    float c = hash21(i + vec2(0.0, 1.0));
    float d = hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

void fragment() {
    // Smooth radial Fresnel falloff: 1.0 at beam center axis, dissolves seamlessly to 0.0 at silhouette edges!
    float ndotv = clamp(abs(dot(normalize(NORMAL), normalize(VIEW))), 0.0, 1.0);
    float radial = pow(ndotv, edge_power);

    // High-speed downward streaming plasma filaments (UV.y goes 0 at sky top -> 1 at ground impact)
    float flow_y = UV.y * 5.5 - TIME * scroll_speed;
    float flow_y2 = UV.y * 11.0 - TIME * (scroll_speed * 1.65);

    float n1 = vnoise(vec2(UV.x * streak_density, flow_y));
    float n2 = vnoise(vec2(UV.x * (streak_density * 2.1) + 2.7, flow_y2));

    // Spiraling helical ionization ribbons running rapidly down the beam
    float helix1 = 0.5 + 0.5 * sin(UV.x * 18.84955 + UV.y * 26.0 - TIME * 19.0 + n1 * 3.0);
    float helix2 = 0.5 + 0.5 * sin(-UV.x * 12.56637 + UV.y * 34.0 - TIME * 24.0 + n2 * 2.5);
    float ribbons = pow(helix1, 3.0) * 0.65 + pow(helix2, 4.0) * 0.45;

    // Fine vertical energy striations + subtle high-frequency plasma pulse
    float streaks = mix(0.68, 1.38, n1 * 0.65 + n2 * 0.35);
    float pulse = 0.92 + 0.14 * sin(TIME * 42.0 + UV.y * 14.0);

    // Vertical atmospheric sky fade near top & blazing impact overdrive at ground (UV.y -> 1.0)
    float sky_fade = smoothstep(0.0, 0.14, UV.y);
    float ground_flare = 1.0 + 1.65 * pow(smoothstep(0.74, 1.0, UV.y), 2.0);

    // Smooth continuous blackbody-to-plasma gradient (outer indigo -> cyan plasma -> blinding white core)
    float core_factor = pow(ndotv, edge_power * 1.55);
    vec3 col = mix(outer_color.rgb, mid_color.rgb, smoothstep(0.08, 0.58, radial));
    col = mix(col, core_color.rgb, clamp(core_factor * 1.15 + ribbons * radial * 0.55, 0.0, 1.0));

    float energy = radial * (streaks + ribbons * 0.85) * pulse * sky_fade * ground_flare;
    ALBEDO = col * intensity * energy;
    ALPHA = clamp(energy * opacity_scale, 0.0, 1.0);
}
