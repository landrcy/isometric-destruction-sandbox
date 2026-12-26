shader_type canvas_item;
render_mode unshaded, blend_disabled;

// Engine 2 SSFR Pass 2A/2B: Separable Narrow-Range Bilateral Depth Filter (Truong & Yuksel 2018)
// Erases all individual sphere curvature into a glass-smooth continuous 3D liquid surface
// while preserving crisp depth-discontinuity silhouettes between foreground & background water!
// Uses exact texelFetch on RGBA16F 18-bit (hi, lo) linear depth encoding (zero banding!).

uniform sampler2D u_depth_tex : filter_nearest, repeat_disable;
uniform vec2 u_blur_dir = vec2(1.0, 0.0);
uniform float u_blur_radius_px = 12.0;
uniform float u_depth_min = 60.0;
uniform float u_depth_range = 120.0;
uniform float u_bilateral_threshold = 1.35; // meters (merges overlapping 0.6m spheres cleanly!)

float decode_linear_depth(vec2 rg) {
    float d_norm = rg.x + rg.y * (1.0 / 256.0);
    return u_depth_min + d_norm * u_depth_range;
}

vec2 encode_linear_depth(float lin_z) {
    float d_norm = clamp((lin_z - u_depth_min) / max(u_depth_range, 1.0), 0.0001, 0.9999);
    float q = d_norm * 256.0;
    return vec2(floor(q) * (1.0 / 256.0), fract(q));
}

void fragment() {
    ivec2 tex_size = textureSize(u_depth_tex, 0);
    ivec2 center_px = clamp(ivec2(floor(UV * vec2(tex_size))), ivec2(0), tex_size - ivec2(1));
    vec4 center_tex = texelFetch(u_depth_tex, center_px, 0);

    // Background pixel (no fluid) stays transparent empty
    if (center_tex.a < 0.5) {
        COLOR = vec4(0.0);
    } else {
        float center_z = decode_linear_depth(center_tex.rg);
        int radius = clamp(int(round(u_blur_radius_px)), 2, 18);
        ivec2 step_px = ivec2(round(u_blur_dir));

        float sigma_s = max(float(radius) * 0.48, 1.0);
        float inv_2sigma_s2 = 0.5 / (sigma_s * sigma_s);

        // Narrow-range threshold: smoothly fuses adjacent spheres while clamping far discontinuities
        float mu = max(u_bilateral_threshold, 0.25);
        float sigma_r = mu * 0.62;
        float inv_2sigma_r2 = 0.5 / (sigma_r * sigma_r);
        float upper_clamp = center_z + mu * 0.85;
        float lower_reject = center_z - mu * 1.45;
        float upper_reject = center_z + mu * 2.25;

        float sum_z = center_z;
        float sum_foam = center_tex.b;
        float sum_w = 1.0;

        for (int i = -radius; i <= radius; i++) {
            if (i == 0) continue;
            ivec2 spx = clamp(center_px + step_px * i, ivec2(0), tex_size - ivec2(1));
            vec4 stex = texelFetch(u_depth_tex, spx, 0);
            if (stex.a < 0.5) continue;

            float sz = decode_linear_depth(stex.rg);
            if (sz < lower_reject || sz > upper_reject) continue;

            // Narrow-range Truong-Yuksel background clamp prevents dark silhouette ringing
            float clamped_z = min(sz, upper_clamp);
            float dz = clamped_z - center_z;

            float fi = float(i);
            float w_s = exp(-(fi * fi) * inv_2sigma_s2);
            float w_r = exp(-(dz * dz) * inv_2sigma_r2);
            float w = w_s * w_r;

            sum_z += clamped_z * w;
            sum_foam += stex.b * w;
            sum_w += w;
        }

        float smooth_z = sum_z / max(sum_w, 1e-5);
        float smooth_foam = sum_foam / max(sum_w, 1e-5);
        vec2 enc = encode_linear_depth(smooth_z);

        COLOR = vec4(enc.x, enc.y, clamp(smooth_foam, 0.0, 1.0), 1.0);
    }
}
