#[compute]
#version 450

// Engine 2: GPU Compute PBF Fluid Water — Macklin & Muller (2013) Position-Based Fluids Solver
// Multi-pass compute shader dispatched via push_data.pass_mode:
//   pass_mode == 0: Compute Poly6 density & Spiky-gradient lambda constraint
//   pass_mode == 1: Compute delta-position push with tensile instability correction (s_corr)
//   pass_mode == 2: Apply delta-position + baseplate & 3D structural occupancy projection
//   pass_mode == 3: Derive velocity from (pred_pos - pos)/dt into race-free scratch buffer
//   pass_mode == 4: XSPH viscosity smoothing, surface foam crests, and commit position

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

const uint EMPTY_SLOT = 0xFFFFFFFFu;
const uint MAX_NEIGHBORS_PER_CELL = 48u;
const float PARTICLE_RADIUS = 0.16;
const float WALL_MARGIN = 0.06;

layout(set = 0, binding = 0, std140) uniform SimParams {
    vec4 grid_origin_cell;   // xyz = occupancy grid origin, w = cell_size
    vec4 hash_origin_h;      // xyz = spatial hash origin, w = smoothing_radius h
    uvec4 grid_dims_count;   // x = gx (64), y = gy (32), z = gz (64), w = active_count
    vec4 sim_dt_grav_plate;  // x = dt, y = gravity, z = half_plate, w = evap_rate
    vec4 pbf_params;         // x = rest_density, y = cfm_eps, z = s_corr_k, w = xsph_visc
    vec4 kernel_consts;      // x = poly6_coeff, y = spiky_grad_coeff, z = inv_w_dq, w = max_speed
    vec4 blast_origin_rad;   // xyz = blast world origin, w = blast radius
    vec4 blast_imp_wind;     // x = blast impulse, yzw = wind_vec.xyz
} params;

layout(set = 0, binding = 1, std430) buffer PosLifeBuf {
    vec4 pos_life[];
};

layout(set = 0, binding = 2, std430) buffer PredPosBuf {
    vec4 pred_pos[];
};

layout(set = 0, binding = 3, std430) buffer VelFoamBuf {
    vec4 vel_foam[];
};

layout(set = 0, binding = 4, std430) buffer LambdaDeltaBuf {
    vec4 lambda_delta[];
};

layout(set = 0, binding = 5, std430) readonly buffer CellHeadBuf {
    uint cell_head[];
};

layout(set = 0, binding = 6, std430) readonly buffer ParticleNextBuf {
    uint particle_next[];
};

layout(set = 0, binding = 7, std430) readonly buffer OccupancyBuf {
    uint occupancy[];
};

layout(push_constant, std430) uniform PushData {
    uint pass_mode;
    uint max_particles;
    uint total_cells;
    uint flags;
} push_data;

float w_poly6(float r2, float h2, float poly6_coeff) {
    if (r2 >= h2) return 0.0;
    float d = h2 - r2;
    return poly6_coeff * d * d * d;
}

vec3 grad_spiky(vec3 diff, float r, float h, float spiky_grad_coeff) {
    if (r <= 1e-5 || r >= h) return vec3(0.0);
    float d = h - r;
    return (spiky_grad_coeff * d * d / r) * diff;
}

uint sample_occupancy(ivec3 c, int gx, int gy, int gz) {
    if (c.x < 0 || c.x >= gx || c.y < 0 || c.y >= gy || c.z < 0 || c.z >= gz) {
        return 0u;
    }
    uint idx = uint(c.x) + uint(c.z) * uint(gx) + uint(c.y) * uint(gx) * uint(gz);
    uint word = occupancy[idx >> 2u];
    return (word >> ((idx & 3u) * 8u)) & 0xFFu;
}

vec3 deterministic_nudge(uint i, uint j) {
    uint h = (i * 73856093u) ^ (j * 19349663u) ^ 0x9E3779B9u;
    float x = float((h & 255u)) / 127.5 - 1.0;
    float y = float(((h >> 8u) & 255u)) / 127.5 - 1.0;
    float z = float(((h >> 16u) & 255u)) / 127.5 - 1.0;
    vec3 v = vec3(x, y + 0.25, z);
    float len = length(v);
    return len > 1e-4 ? (v / len) : vec3(0.0, 1.0, 0.0);
}

vec3 project_constraints(vec3 prev_p, vec3 p) {
    float half_plate = params.sim_dt_grav_plate.z;

    // 1. Floating Architectural Baseplate projection ([-halfPlate, +halfPlate], y >= 0)
    // Allows clean spillover over slab edges into the void when outside [-halfPlate, +halfPlate].
    if (abs(p.x) <= half_plate && abs(p.z) <= half_plate) {
        if (prev_p.y >= -0.25 && p.y < PARTICLE_RADIUS) {
            p.y = PARTICLE_RADIUS;
        } else if (prev_p.y < -0.25 && p.y > -2.15 && p.y < PARTICLE_RADIUS) {
            // Keep waterfall droplets outside the 2m slab skirt
            float dx = half_plate - abs(p.x);
            float dz = half_plate - abs(p.z);
            if (dx < dz) {
                p.x = (p.x >= 0.0 ? 1.0 : -1.0) * (half_plate + WALL_MARGIN);
            } else {
                p.z = (p.z >= 0.0 ? 1.0 : -1.0) * (half_plate + WALL_MARGIN);
            }
        }
    }

    // 2. 3D Structural Occupancy Grid projection (2-pass watertight slab-entry + fallback)
    float cell_size = max(params.grid_origin_cell.w, 1e-4);
    float inv_cell = 1.0 / cell_size;
    int gx = int(params.grid_dims_count.x);
    int gy = int(params.grid_dims_count.y);
    int gz = int(params.grid_dims_count.z);

    for (int pass = 0; pass < 2; pass++) {
        ivec3 oc = ivec3(floor((p - params.grid_origin_cell.xyz) * inv_cell));
        if (sample_occupancy(oc, gx, gy, gz) == 0u) break;

        vec3 cell_min = params.grid_origin_cell.xyz + vec3(oc) * cell_size;
        vec3 cell_max = cell_min + vec3(cell_size);
        ivec3 pc = ivec3(floor((prev_p - params.grid_origin_cell.xyz) * inv_cell));

        bool resolved = false;
        if (pc != oc && sample_occupancy(pc, gx, gy, gz) == 0u) {
            vec3 delta = p - prev_p;
            float best_t = -1.0;
            int hit_axis = -1;
            float hit_coord = 0.0;

            if (prev_p.x <= cell_min.x && delta.x > 1e-6) {
                float t = (cell_min.x - prev_p.x) / delta.x;
                if (t >= best_t) { best_t = t; hit_axis = 0; hit_coord = cell_min.x - WALL_MARGIN; }
            } else if (prev_p.x >= cell_max.x && delta.x < -1e-6) {
                float t = (cell_max.x - prev_p.x) / delta.x;
                if (t >= best_t) { best_t = t; hit_axis = 1; hit_coord = cell_max.x + WALL_MARGIN; }
            }

            if (prev_p.y <= cell_min.y && delta.y > 1e-6) {
                float t = (cell_min.y - prev_p.y) / delta.y;
                if (t >= best_t) { best_t = t; hit_axis = 2; hit_coord = cell_min.y - WALL_MARGIN; }
            } else if (prev_p.y >= cell_max.y && delta.y < -1e-6) {
                float t = (cell_max.y - prev_p.y) / delta.y;
                if (t >= best_t) { best_t = t; hit_axis = 3; hit_coord = cell_max.y + WALL_MARGIN; }
            }

            if (prev_p.z <= cell_min.z && delta.z > 1e-6) {
                float t = (cell_min.z - prev_p.z) / delta.z;
                if (t >= best_t) { best_t = t; hit_axis = 4; hit_coord = cell_min.z - WALL_MARGIN; }
            } else if (prev_p.z >= cell_max.z && delta.z < -1e-6) {
                float t = (cell_max.z - prev_p.z) / delta.z;
                if (t >= best_t) { best_t = t; hit_axis = 5; hit_coord = cell_max.z + WALL_MARGIN; }
            }

            if (hit_axis >= 0) {
                if (hit_axis <= 1) p.x = hit_coord;
                else if (hit_axis <= 3) p.y = hit_coord;
                else p.z = hit_coord;
                resolved = true;
            }
        }

        if (!resolved) {
            float best_dist = 1e9;
            int best_axis = 3;
            vec3 rel = p - cell_min;

            if (sample_occupancy(oc + ivec3(-1, 0, 0), gx, gy, gz) == 0u && rel.x < best_dist) {
                best_dist = rel.x; best_axis = 0;
            }
            if (sample_occupancy(oc + ivec3(1, 0, 0), gx, gy, gz) == 0u && (cell_size - rel.x) < best_dist) {
                best_dist = cell_size - rel.x; best_axis = 1;
            }
            if (sample_occupancy(oc + ivec3(0, -1, 0), gx, gy, gz) == 0u && oc.y > 0 && rel.y < best_dist) {
                best_dist = rel.y; best_axis = 2;
            }
            if (sample_occupancy(oc + ivec3(0, 1, 0), gx, gy, gz) == 0u && (cell_size - rel.y) < best_dist) {
                best_dist = cell_size - rel.y; best_axis = 3;
            }
            if (sample_occupancy(oc + ivec3(0, 0, -1), gx, gy, gz) == 0u && rel.z < best_dist) {
                best_dist = rel.z; best_axis = 4;
            }
            if (sample_occupancy(oc + ivec3(0, 0, 1), gx, gy, gz) == 0u && (cell_size - rel.z) < best_dist) {
                best_dist = cell_size - rel.z; best_axis = 5;
            }

            if (best_axis == 0) p.x = cell_min.x - WALL_MARGIN;
            else if (best_axis == 1) p.x = cell_max.x + WALL_MARGIN;
            else if (best_axis == 2) p.y = cell_min.y - WALL_MARGIN;
            else if (best_axis == 3) p.y = cell_max.y + WALL_MARGIN;
            else if (best_axis == 4) p.z = cell_min.z - WALL_MARGIN;
            else p.z = cell_max.z + WALL_MARGIN;
        }
    }

    return p;
}

void main() {
    uint gid = gl_GlobalInvocationID.x;
    uint active_count = min(params.grid_dims_count.w, push_data.max_particles);
    if (gid >= active_count) {
        return;
    }

    vec4 pl = pos_life[gid];
    if (pl.w <= 0.0) {
        return;
    }

    float h = params.hash_origin_h.w;
    float h2 = h * h;
    float inv_cell = 1.0 / max(params.grid_origin_cell.w, 1e-4);
    int gx = int(params.grid_dims_count.x);
    int gy = int(params.grid_dims_count.y);
    int gz = int(params.grid_dims_count.z);
    float rho0 = max(params.pbf_params.x, 1.0);
    float poly6_c = params.kernel_consts.x;
    float spiky_c = params.kernel_consts.y;

    // -------------------------------------------------------------------------
    // Pass 0: Density (Poly6) & Lambda Constraint (Spiky Gradient + CFM eps)
    // -------------------------------------------------------------------------
    if (push_data.pass_mode == 0u) {
        vec3 pi = pred_pos[gid].xyz;
        ivec3 min_c = max(ivec3(0), ivec3(floor((pi - vec3(h) - params.hash_origin_h.xyz) * inv_cell)));
        ivec3 max_c = min(ivec3(gx - 1, gy - 1, gz - 1), ivec3(floor((pi + vec3(h) - params.hash_origin_h.xyz) * inv_cell)));

        // Self-density contribution W_poly6(0, h)
        float rho = w_poly6(0.0, h2, poly6_c);
        vec3 grad_i = vec3(0.0);
        float sum_grad_sq = 0.0;

        for (int cy = min_c.y; cy <= max_c.y; cy++) {
            for (int cz = min_c.z; cz <= max_c.z; cz++) {
                for (int cx = min_c.x; cx <= max_c.x; cx++) {
                    uint cell_idx = uint(cx) + uint(cz) * uint(gx) + uint(cy) * uint(gx) * uint(gz);
                    uint j = cell_head[cell_idx];
                    uint iter = 0u;
                    while (j != EMPTY_SLOT && iter < MAX_NEIGHBORS_PER_CELL) {
                        if (j != gid && pos_life[j].w > 0.0) {
                            vec3 diff = pi - pred_pos[j].xyz;
                            float r2 = dot(diff, diff);
                            if (r2 < h2) {
                                rho += w_poly6(r2, h2, poly6_c);
                                float r = sqrt(r2);
                                vec3 grad_j = grad_spiky(diff, r, h, spiky_c) / rho0;
                                grad_i += grad_j;
                                sum_grad_sq += dot(grad_j, grad_j);
                            }
                        }
                        j = particle_next[j];
                        iter++;
                    }
                }
            }
        }

        // Unilateral incompressibility constraint C_i = max(0, rho/rho0 - 1)
        float ci = max(0.0, rho / rho0 - 1.0);
        float denom = dot(grad_i, grad_i) + sum_grad_sq + params.pbf_params.y;
        float lambda_i = (ci > 0.0) ? (-ci / max(denom, 1e-4)) : 0.0;

        pred_pos[gid].w = rho;
        lambda_delta[gid].w = lambda_i;
        return;
    }

    // -------------------------------------------------------------------------
    // Pass 1: Delta-Position Push with Tensile Instability Correction (s_corr)
    // -------------------------------------------------------------------------
    if (push_data.pass_mode == 1u) {
        vec3 pi = pred_pos[gid].xyz;
        float lambda_i = lambda_delta[gid].w;
        float k_corr = params.pbf_params.z;
        float inv_w_dq = params.kernel_consts.z;
        ivec3 min_c = max(ivec3(0), ivec3(floor((pi - vec3(h) - params.hash_origin_h.xyz) * inv_cell)));
        ivec3 max_c = min(ivec3(gx - 1, gy - 1, gz - 1), ivec3(floor((pi + vec3(h) - params.hash_origin_h.xyz) * inv_cell)));

        vec3 dp = vec3(0.0);

        for (int cy = min_c.y; cy <= max_c.y; cy++) {
            for (int cz = min_c.z; cz <= max_c.z; cz++) {
                for (int cx = min_c.x; cx <= max_c.x; cx++) {
                    uint cell_idx = uint(cx) + uint(cz) * uint(gx) + uint(cy) * uint(gx) * uint(gz);
                    uint j = cell_head[cell_idx];
                    uint iter = 0u;
                    while (j != EMPTY_SLOT && iter < MAX_NEIGHBORS_PER_CELL) {
                        if (j != gid && pos_life[j].w > 0.0) {
                            vec3 diff = pi - pred_pos[j].xyz;
                            float r2 = dot(diff, diff);
                            if (r2 < h2) {
                                float r = sqrt(r2);
                                if (r <= 1e-4) {
                                    dp += deterministic_nudge(gid, j) * (0.04 * h);
                                } else {
                                    float lambda_j = lambda_delta[j].w;
                                    float ratio = w_poly6(r2, h2, poly6_c) * inv_w_dq;
                                    float r_sq = ratio * ratio;
                                    float s_corr = -k_corr * (r_sq * r_sq);
                                    dp += (lambda_i + lambda_j + s_corr) * grad_spiky(diff, r, h, spiky_c);

                                    // Mild mid-range surface-tension cohesion keeps free-surface water fused into sheets
                                    if (r > 0.42 * h && lambda_i == 0.0 && lambda_j == 0.0) {
                                        float t_coh = (r - 0.42 * h) / (0.58 * h);
                                        float coh_w = sin(t_coh * 3.14159265) * k_corr * 2.6;
                                        dp -= (diff / r) * (coh_w * rho0 * h);
                                    }
                                }
                            }
                        }
                        j = particle_next[j];
                        iter++;
                    }
                }
            }
        }

        dp /= rho0;
        float max_dp = 0.036 * h;
        float dp_len = length(dp);
        if (dp_len > max_dp) {
            dp *= (max_dp / dp_len);
        }

        lambda_delta[gid].xyz = dp;
        return;
    }

    // -------------------------------------------------------------------------
    // Pass 2: Apply Delta-Position & Project Against Baseplate + Occupancy Grid
    // -------------------------------------------------------------------------
    if (push_data.pass_mode == 2u) {
        vec3 prev_p = pred_pos[gid].xyz;
        vec3 new_p = prev_p + lambda_delta[gid].xyz;
        new_p = project_constraints(prev_p, new_p);
        pred_pos[gid].xyz = new_p;
        return;
    }

    // -------------------------------------------------------------------------
    // Pass 3: Derive Velocity from Position Delta into Race-Free Scratch Buffer
    // -------------------------------------------------------------------------
    if (push_data.pass_mode == 3u) {
        float dt = max(params.sim_dt_grav_plate.x, 1e-4);
        vec3 p_star = pred_pos[gid].xyz;
        vec3 v = (p_star - pl.xyz) / dt;

        // Concrete slab viscous boundary drag so pools settle densely instead of skating 20m
        float half_plate = params.sim_dt_grav_plate.z;
        if (abs(p_star.x) <= half_plate && abs(p_star.z) <= half_plate && p_star.y <= PARTICLE_RADIUS + 0.04) {
            v.xz *= 0.955;
            if (v.y < 0.0) v.y = 0.0;
        }

        float max_spd = params.kernel_consts.w;
        float spd = length(v);
        if (spd > max_spd) {
            v *= (max_spd / spd);
        }

        vel_foam[gid].xyz = v;
        lambda_delta[gid].xyz = v; // snapshot for race-free XSPH neighbor reads in Pass 4
        return;
    }

    // -------------------------------------------------------------------------
    // Pass 4: XSPH Viscosity Smoothing, Foam Crest Calculation & Position Commit
    // -------------------------------------------------------------------------
    if (push_data.pass_mode == 4u) {
        vec3 pi = pred_pos[gid].xyz;
        vec3 vi = lambda_delta[gid].xyz;

        // During rewind evaporation the spatial hash is skipped; commit mist position directly
        if (params.sim_dt_grav_plate.w > 0.0) {
            vel_foam[gid].xyz = vi;
            pos_life[gid].xyz = pi;
            return;
        }

        float rho_i = max(pred_pos[gid].w, rho0);
        float c_xsph = clamp(params.pbf_params.w, 0.005, 0.45);
        ivec3 min_c = max(ivec3(0), ivec3(floor((pi - vec3(h) - params.hash_origin_h.xyz) * inv_cell)));
        ivec3 max_c = min(ivec3(gx - 1, gy - 1, gz - 1), ivec3(floor((pi + vec3(h) - params.hash_origin_h.xyz) * inv_cell)));

        vec3 visc_sum = vec3(0.0);
        float weight_sum = 0.0;
        float shear_acc = 0.0;
        uint neighbor_cnt = 0u;

        for (int cy = min_c.y; cy <= max_c.y; cy++) {
            for (int cz = min_c.z; cz <= max_c.z; cz++) {
                for (int cx = min_c.x; cx <= max_c.x; cx++) {
                    uint cell_idx = uint(cx) + uint(cz) * uint(gx) + uint(cy) * uint(gx) * uint(gz);
                    uint j = cell_head[cell_idx];
                    uint iter = 0u;
                    while (j != EMPTY_SLOT && iter < MAX_NEIGHBORS_PER_CELL) {
                        if (j != gid && pos_life[j].w > 0.0) {
                            vec3 diff = pi - pred_pos[j].xyz;
                            float r2 = dot(diff, diff);
                            if (r2 < h2) {
                                float w = w_poly6(r2, h2, poly6_c) / rho_i;
                                vec3 v_diff = lambda_delta[j].xyz - vi;
                                visc_sum += v_diff * w;
                                weight_sum += w;
                                shear_acc += length(v_diff) * w;
                                neighbor_cnt++;
                            }
                        }
                        j = particle_next[j];
                        iter++;
                    }
                }
            }
        }

        // Normalize XSPH blend if dense to guarantee unconditional stability
        float xsph_scale = c_xsph;
        if (weight_sum > 0.0 && xsph_scale * weight_sum > 0.85) {
            xsph_scale = 0.85 / weight_sum;
        }
        vec3 v_final = vi + xsph_scale * visc_sum;

        float max_spd = params.kernel_consts.w;
        float spd = length(v_final);
        if (spd > max_spd) {
            v_final *= (max_spd / spd);
            spd = max_spd;
        }

        // Dynamic velocity + surface-exposure foam metric (0..1)
        float surface_factor = clamp(1.0 - float(neighbor_cnt) / 20.0, 0.0, 1.0);
        float speed_foam = smoothstep(3.2, 16.0, spd);
        float shear_foam = clamp(shear_acc * 0.25, 0.0, 1.0);
        float target_foam = clamp(speed_foam * (0.45 + 0.55 * surface_factor) + shear_foam * 0.45, 0.0, 1.0);
        float prev_foam = vel_foam[gid].w;
        float dt = max(params.sim_dt_grav_plate.x, 1e-4);
        float foam = (target_foam > prev_foam)
            ? mix(prev_foam, target_foam, clamp(dt * 10.0, 0.0, 1.0))
            : max(0.0, prev_foam - dt * 0.65);

        vel_foam[gid] = vec4(v_final, foam);
        pos_life[gid].xyz = pi;
    }
}
