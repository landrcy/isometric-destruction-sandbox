#[compute]
#version 450

// Engine 2: GPU Compute PBF Fluid Water — Uniform 3D Spatial Hash Grid
// Supports 64x32x64 uniform grid with lock-free atomic linked lists:
//   pass_mode == 0: Clear cell_head[] to EMPTY_SLOT (0xFFFFFFFF)
//   pass_mode == 1: Atomically insert active particles into cell_head[] / particle_next[]

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

const uint EMPTY_SLOT = 0xFFFFFFFFu;

layout(set = 0, binding = 0, std140) uniform SimParams {
    vec4 grid_origin_cell;   // xyz = occupancy grid origin, w = cell_size
    vec4 hash_origin_h;      // xyz = spatial hash origin, w = smoothing_radius h
    uvec4 grid_dims_count;   // x = gx (64), y = gy (32), z = gz (64), w = active_count
    vec4 sim_dt_grav_plate;  // x = dt, y = gravity, z = half_plate, w = evap_rate
    vec4 pbf_params;         // x = rest_density, y = cfm_eps, z = s_corr_k, w = xsph_visc
    vec4 kernel_consts;      // x = poly6_coeff, y = spiky_grad_coeff, z = inv_w_dq, w = max_speed
    vec4 blast_origin_rad;   // xyz = blast world origin, w = blast radius (<=0 inactive)
    vec4 blast_imp_wind;     // x = blast impulse, yzw = wind_vec.xyz
} params;

layout(set = 0, binding = 1, std430) readonly buffer PredPosBuf {
    vec4 pred_pos[];
};

layout(set = 0, binding = 2, std430) readonly buffer PosLifeBuf {
    vec4 pos_life[];
};

layout(set = 0, binding = 3, std430) buffer CellHeadBuf {
    uint cell_head[];
};

layout(set = 0, binding = 4, std430) buffer ParticleNextBuf {
    uint particle_next[];
};

layout(push_constant, std430) uniform PushData {
    uint pass_mode;
    uint max_particles;
    uint total_cells;
    uint flags;
} push_data;

void main() {
    uint gid = gl_GlobalInvocationID.x;

    // Pass 0: Clear uniform 3D spatial hash cell heads
    if (push_data.pass_mode == 0u) {
        if (gid < push_data.total_cells) {
            cell_head[gid] = EMPTY_SLOT;
        }
        return;
    }

    // Pass 1: Atomic particle insertion into 64x32x64 uniform spatial hash grid
    uint active_count = min(params.grid_dims_count.w, push_data.max_particles);
    if (gid >= active_count) {
        return;
    }

    float life = pos_life[gid].w;
    if (life <= 0.0) {
        particle_next[gid] = EMPTY_SLOT;
        return;
    }

    vec3 p = pred_pos[gid].xyz;
    float inv_cell = 1.0 / max(params.grid_origin_cell.w, 1e-4);
    ivec3 c = ivec3(floor((p - params.hash_origin_h.xyz) * inv_cell));

    int gx = int(params.grid_dims_count.x);
    int gy = int(params.grid_dims_count.y);
    int gz = int(params.grid_dims_count.z);

    if (c.x < 0 || c.x >= gx || c.y < 0 || c.y >= gy || c.z < 0 || c.z >= gz) {
        particle_next[gid] = EMPTY_SLOT;
        return;
    }

    uint cell_idx = uint(c.x) + uint(c.z) * uint(gx) + uint(c.y) * uint(gx) * uint(gz);
    uint prev = atomicExchange(cell_head[cell_idx], gid);
    particle_next[gid] = prev;
}
