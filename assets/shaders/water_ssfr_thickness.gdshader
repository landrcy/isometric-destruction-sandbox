shader_type spatial;
render_mode unshaded, blend_add, depth_draw_never, depth_test_disabled, cull_disabled;

// Engine 2 SSFR Pass 1B: Additive Fluid Optical Thickness, Foam & Turbulence Accumulation
// Renders into a half-resolution HDR (RGBA16F) offscreen SubViewport using pure additive blending.
// Output RGBA16F (accumulated sum along every camera ray):
//   R = accumulated fluid optical thickness (meters-equivalent, drives Beer-Lambert depth tint)
//   G = accumulated velocity/shear foam energy
//   B = accumulated flow speed energy (drives turbulent surface ripples & spray shimmer)

global uniform float u_slice_y;

uniform float u_evap_alpha : hint_range(0.0, 1.0) = 1.0;

varying vec3 v_world_pos;
varying vec4 v_custom; // r = foam, g = speed_norm, b = life_alpha, a = density_norm
varying float v_radius;

void vertex() {
    vec3 world_center = (MODEL_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
    // Slightly broader thickness kernel than depth sphere for smooth continuous Beer-Lambert pooling
    float diameter = length(MODEL_MATRIX[0].xyz) * 1.18;

    v_world_pos = world_center;
    v_custom = INSTANCE_CUSTOM;
    v_radius = diameter * 0.5;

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

    // Smooth spherical chord thickness kernel
    float chord = sqrt(max(0.0, 1.0 - r2)) * (1.0 - r2 * 0.22);
    float thick = chord * v_radius * 0.92 * life;
    float foam_energy = thick * clamp(v_custom.r * 1.15 + v_custom.g * 0.42, 0.0, 1.6);
    float speed_energy = thick * clamp(v_custom.g, 0.0, 1.0);

    // ALPHA = 1.0 so hardware blend_add adds exact linear ALBEDO values into RGBA16F
    ALBEDO = vec3(thick, foam_energy, speed_energy);
    ALPHA = 1.0;
}
