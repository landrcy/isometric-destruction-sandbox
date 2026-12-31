shader_type spatial;
render_mode unshaded, blend_mix, cull_disabled, depth_draw_never;

// Multi-tone procedural blooming laser beam shader (works crisply in both Daylight & Dark modes!)
// - Radial 3-stop Fresnel plasma gradient: incandescent core -> hot mid-sheath -> deep saturated bloom rim
// - World-space traveling energy pulses & helical plasma filaments streaming from nozzle (UV.y=0) to target (UV.y=1)
// - High-HDR emission triggers real WorldEnvironment optical bloom without washing out to flat white!
uniform vec3 core_color : source_color = vec3(1.0, 0.94, 0.80);
uniform vec3 inner_color : source_color = vec3(1.0, 0.30, 0.05);
uniform vec3 mid_color : source_color = vec3(0.98, 0.06, 0.06);
uniform vec3 outer_color : source_color = vec3(0.62, 0.01, 0.14);

uniform float beam_length = 12.0;
uniform float intensity = 3.2;
uniform float edge_power = 2.1;
uniform float core_power = 6.5;
uniform float scroll_speed = 24.0;
uniform float opacity_scale = 0.94;
uniform float halo_mode = 0.0; // 0.0 = multi-tone plasma beam, 1.0 = wide soft optical bloom aura

void fragment() {
    // 1. Soft radial Fresnel falloff (1.0 at exact center spine, 0.0 smoothly at cylinder rim -> zero hard edges!)
    float ndotv = clamp(abs(dot(normalize(NORMAL), normalize(VIEW))), 0.0, 1.0);
    float fresnel = pow(ndotv, edge_power);
    float hot_spine = pow(ndotv, core_power);

    // 2. World-space distance along beam so traveling energy pulses keep consistent wavelength from 1m to 160m!
    float dist_m = UV.y * max(beam_length, 0.25);
    float t = TIME * scroll_speed;

    // Fast outward-streaming energy packets + dual counter-spiraling plasma ribbons
    float wave_a = 0.5 + 0.5 * sin(dist_m * 3.4 - t + UV.x * 6.28318 * 2.0);
    float wave_b = 0.5 + 0.5 * sin(dist_m * 7.8 - t * 1.45 - UV.x * 6.28318 * 3.0);
    float pulse = 0.5 + 0.5 * sin(dist_m * 1.65 - t * 0.85);
    float plasma = mix(0.68, 1.32, 0.55 * wave_a + 0.30 * wave_b + 0.15 * pulse);

    // Nozzle muzzle flare (dist_m near 0) + subtle longitudinal shimmer
    float muzzle_boost = exp(-dist_m * 2.4) * 0.45;
    float shimmer = 0.92 + 0.10 * sin(TIME * 48.0 + dist_m * 1.9);

    vec3 col;
    float alpha;

    if (halo_mode > 0.5) {
        // Wide soft optical bloom aura around the beam (smooth saturated crimson-magenta / sapphire-cyan glow)
        float soft = pow(ndotv, 2.8);
        col = mix(outer_color, mid_color, smoothstep(0.08, 0.72, ndotv));
        col = mix(col, inner_color, smoothstep(0.62, 0.98, ndotv) * 0.55);
        col *= (1.15 + 0.35 * pulse + muzzle_boost) * intensity * shimmer;
        alpha = clamp(soft * opacity_scale * (0.82 + 0.24 * wave_a), 0.0, 0.72);
    } else {
        // Rich 4-stop multi-tone laser beam: deep rim -> crimson/cyan body -> hot orange/aqua sheath -> white-hot filament
        col = mix(outer_color, mid_color, smoothstep(0.02, 0.38, fresnel));
        col = mix(col, inner_color, smoothstep(0.30, 0.74, fresnel) * (0.75 + 0.25 * wave_a));
        col = mix(col, core_color, clamp(hot_spine * (0.95 + 0.30 * wave_b) + muzzle_boost * fresnel, 0.0, 1.0));
        col *= plasma * intensity * shimmer;
        alpha = clamp(pow(ndotv, 1.25) * opacity_scale * (0.90 + 0.16 * wave_a), 0.0, 0.98);
    }

    ALBEDO = col;
    EMISSION = col;
    ALPHA = alpha;
}
