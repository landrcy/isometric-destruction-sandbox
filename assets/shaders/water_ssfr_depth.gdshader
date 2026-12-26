shader_type spatial;
render_mode unshaded, depth_draw_always, cull_disabled;

// Engine 2 SSFR Pass 1A: Fluid Surface Sphere Depth + 18-bit Linear View-Space Depth Encoder
// Renders into an HDR (RGBA16F) offscreen SubViewport with hardware Z-buffer sphere intersection.
// Works identically in BOTH Telephoto Perspective (16 deg) AND True Orthographic cameras!
// Output RGBA16F:
//   R = high 8-bit exact binary slice of normalized linear view depth
//   G = low fractional remainder (18-bit total precision -> ~0.42mm resolution across 112m range)
//   B = front-surface foam hint (0..1)
//   A = 1.0 (fluid presence mask; cleared background is 0.0)

global uniform float u_slice_y;

uniform float u_depth_min = 60.0;
uniform float u_depth_range = 120.0;
uniform float u_evap_alpha : hint_range(0.0, 1.0) = 1.0;

varying vec3 v_world_pos;
varying vec4 v_custom; // r = foam, g = speed_norm, b = life_alpha, a = density_norm
varying float v_radius;

void vertex() {
    vec3 world_center = (MODEL_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
    float diameter = length(MODEL_MATRIX[0].xyz);

    v_world_pos = world_center;
    v_custom = INSTANCE_CUSTOM;
    v_radius = diameter * 0.5;

    // Camera-aligned billboard quad in view space (exact for Perspective & Orthographic)
    MODELVIEW_MATRIX = VIEW_MATRIX * mat4(
        INV_VIEW_MATRIX[0] * diameter,
        INV_VIEW_MATRIX[1] * diameter,
        INV_VIEW_MATRIX[2] * diameter,
        MODEL_MATRIX[3]
    );
}

void fragment() {
    if (v_world_pos.y > u_slice_y + 0.15) {
        discard;
    }

    float life = clamp(v_custom.b * u_evap_alpha, 0.0, 1.0);
    if (life <= 0.015) {
        discard;
    }

    vec2 p = UV * 2.0 - 1.0;
    float r2 = dot(p, p);
    if (r2 >= 1.0) {
        discard;
    }

    // Exact analytic 3D sphere surface point along camera view axis
    float nz = sqrt(max(0.0, 1.0 - r2));
    vec3 surf_view = vec3(VERTEX.xy, VERTEX.z + nz * v_radius);

    // Write exact hardware sphere depth for true 3D sphere-sphere Z-buffer intersection
    vec4 clip_pos = PROJECTION_MATRIX * vec4(surf_view, 1.0);
    DEPTH = clip_pos.z / max(abs(clip_pos.w), 1e-5) * sign(clip_pos.w + 1e-7);

    // Encode exact linear view-space depth (-surf_view.z > 0) into 18-bit (hi, lo) in RGBA16F
    float lin_z = -surf_view.z;
    float d_norm = clamp((lin_z - u_depth_min) / max(u_depth_range, 1.0), 0.0001, 0.9999);
    float q = d_norm * 256.0;
    float hi = floor(q) * (1.0 / 256.0);
    float lo = fract(q);

    ALBEDO = vec3(hi, lo, clamp(v_custom.r, 0.0, 1.0));
    ALPHA = 1.0;
}
