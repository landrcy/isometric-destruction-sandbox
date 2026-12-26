#[compute]
#version 450

// Engine 2: GPU Compute PBF Fluid Water — Integration, External Forces, Blast Shockwave,
// Floating Baseplate Edge Spillover, 3D Structural Occupancy Collision & Rewind Evaporation.

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

const float PARTICLE_RADIUS = 0.16;
const float WALL_MARGIN = 0.06;
const float VOID_CULL_Y = -42.0;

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

layout(set = 0, binding = 1, std430) buffer PosLifeBuf {
    vec4 pos_life[];
};

layout(set = 0, binding = 2, std430) buffer PredPosBuf {
    vec4 pred_pos[];
};

layout(set = 0, binding = 3, std430) buffer VelFoamBuf {
    vec4 vel_foam[];
};

layout(set = 0, binding = 4, std430) readonly buffer OccupancyBuf {
    uint occupancy[];
};

layout(push_constant, std430) uniform PushData {
    uint pass_mode;
    uint max_particles;
    uint total_cells;
    uint flags;
} push_data;

uint sample_occupancy(ivec3 c, int gx, int gy, int gz) {
    if (c.x < 0 || c.x >= gx || c.y < 0 || c.y >= gy || c.z < 0 || c.z >= gz) {
        return 0u;
    }
    uint idx = uint(c.x) + uint(c.z) * uint(gx) + uint(c.y) * uint(gx) * uint(gz);
    uint word = occupancy[idx >> 2u];
    return (word >> ((idx & 3u) * 8u)) & 0xFFu;
}

void main() {
    uint gid = gl_GlobalInvocationID.x;
    uint active_count = min(params.grid_dims_count.w, push_data.max_particles);
    if (gid >= active_count) {
        return;
    }

    vec4 pl = pos_life[gid];
    float life = pl.w;
    if (life <= 0.0) {
        pred_pos[gid] = vec4(0.0, -1000.0, 0.0, 0.0);
        return;
    }

    float dt = max(params.sim_dt_grav_plate.x, 1e-4);
    float gravity = params.sim_dt_grav_plate.y;
    float half_plate = params.sim_dt_grav_plate.z;
    float evap_rate = params.sim_dt_grav_plate.w;
    float max_speed = params.kernel_consts.w;

    vec3 pos = pl.xyz;
    vec4 vf = vel_foam[gid];
    vec3 vel = vf.xyz;
    float foam = vf.w;

    // 1. Rewind evaporation fade (0.5s smooth vapor rise & clear)
    if (evap_rate > 0.0) {
        life -= evap_rate * dt;
        if (life <= 0.0) {
            pos_life[gid] = vec4(0.0, -1000.0, 0.0, 0.0);
            pred_pos[gid] = vec4(0.0, -1000.0, 0.0, 0.0);
            vel_foam[gid] = vec4(0.0);
            return;
        }
        // Gentle misty upward drift during rewind evaporation
        vel.y += 5.5 * dt;
        vel.xz *= max(0.0, 1.0 - 2.5 * dt);
        foam = min(1.0, foam + dt * 2.0);
    } else {
        // 2. Gravity, subtle airborne wind nudge, and cohesive aerodynamic spray drag
        vel.y += gravity * dt;
        vec3 wind = params.blast_imp_wind.yzw;
        if (pos.y > 1.6) {
            vel += wind * (0.03 * dt);
        }
        float pre_spd = length(vel);
        float air_drag = (pre_spd > 4.0) ? 0.38 : 0.14;
        vel *= max(0.0, 1.0 - air_drag * dt);
    }

    // 3. Blast shockwave splash impulse
    float blast_rad = params.blast_origin_rad.w;
    if (blast_rad > 0.01) {
        vec3 diff = pos - params.blast_origin_rad.xyz;
        float dist = length(diff);
        if (dist < blast_rad) {
            float falloff = 1.0 - dist / blast_rad;
            vec3 dir = (dist > 1e-3) ? (diff / dist) : vec3(0.0, 1.0, 0.0);
            float impulse_kick = params.blast_imp_wind.x * 0.065 * falloff * falloff;
            vel += normalize(dir + vec3(0.0, 0.45, 0.0)) * min(impulse_kick, max_speed * 0.85);
            foam = min(1.0, foam + falloff * 0.9);
        }
    }

    // Clamp velocity for numerical stability
    float spd = length(vel);
    if (spd > max_speed) {
        vel *= (max_speed / spd);
    }

    // 4. Semi-implicit Euler predicted position
    vec3 next_pos = pos + vel * dt;

    // 5. Floating Architectural Baseplate Collision ([-halfPlate, +halfPlate], y >= 0)
    // Water outside [-halfPlate, +halfPlate] pours cleanly OVER the slab edges into the void!
    if (abs(next_pos.x) <= half_plate && abs(next_pos.z) <= half_plate) {
        if (pos.y >= -0.25 && next_pos.y < PARTICLE_RADIUS) {
            next_pos.y = PARTICLE_RADIUS;
            if (vel.y < 0.0) {
                // Absorb vertical impact energy like real water hitting concrete (minimal bounce)
                vel.y = -vel.y * 0.02;
            }
            vel.xz *= 0.945;
        } else if (pos.y < -0.25 && next_pos.y > -2.15 && next_pos.y < PARTICLE_RADIUS) {
            // Deflect waterfall droplets cleanly outside the 2.0m thick baseplate edge skirt
            float dx = half_plate - abs(next_pos.x);
            float dz = half_plate - abs(next_pos.z);
            if (dx < dz) {
                float sx = (next_pos.x >= 0.0) ? 1.0 : -1.0;
                next_pos.x = sx * (half_plate + WALL_MARGIN);
                vel.x = sx * abs(vel.x) * 0.25;
            } else {
                float sz = (next_pos.z >= 0.0) ? 1.0 : -1.0;
                next_pos.z = sz * (half_plate + WALL_MARGIN);
                vel.z = sz * abs(vel.z) * 0.25;
            }
        }
    }

    // Recycle particles that have fallen deep into the void below the floating baseplate
    if (next_pos.y < VOID_CULL_Y) {
        pos_life[gid] = vec4(0.0, -1000.0, 0.0, 0.0);
        pred_pos[gid] = vec4(0.0, -1000.0, 0.0, 0.0);
        vel_foam[gid] = vec4(0.0);
        return;
    }

    // 6. 3D Structural Occupancy Grid Collision (2-pass watertight slab-entry + fallback pushout)
    float cell_size = max(params.grid_origin_cell.w, 1e-4);
    float inv_cell = 1.0 / cell_size;
    int gx = int(params.grid_dims_count.x);
    int gy = int(params.grid_dims_count.y);
    int gz = int(params.grid_dims_count.z);

    bool hit_occ = false;
    for (int pass = 0; pass < 2; pass++) {
        ivec3 oc = ivec3(floor((next_pos - params.grid_origin_cell.xyz) * inv_cell));
        uint occ = sample_occupancy(oc, gx, gy, gz);
        if (occ == 0u) break;

        hit_occ = true;
        vec3 cell_min = params.grid_origin_cell.xyz + vec3(oc) * cell_size;
        vec3 cell_max = cell_min + vec3(cell_size);
        ivec3 pc = ivec3(floor((pos - params.grid_origin_cell.xyz) * inv_cell));

        bool resolved = false;
        if (pc != oc && sample_occupancy(pc, gx, gy, gz) == 0u) {
            vec3 delta = next_pos - pos;
            float best_t = -1.0;
            int hit_axis = -1;
            float hit_coord = 0.0;

            if (pos.x <= cell_min.x && delta.x > 1e-6) {
                float t = (cell_min.x - pos.x) / delta.x;
                if (t >= best_t) { best_t = t; hit_axis = 0; hit_coord = cell_min.x - WALL_MARGIN; }
            } else if (pos.x >= cell_max.x && delta.x < -1e-6) {
                float t = (cell_max.x - pos.x) / delta.x;
                if (t >= best_t) { best_t = t; hit_axis = 1; hit_coord = cell_max.x + WALL_MARGIN; }
            }

            if (pos.y <= cell_min.y && delta.y > 1e-6) {
                float t = (cell_min.y - pos.y) / delta.y;
                if (t >= best_t) { best_t = t; hit_axis = 2; hit_coord = cell_min.y - WALL_MARGIN; }
            } else if (pos.y >= cell_max.y && delta.y < -1e-6) {
                float t = (cell_max.y - pos.y) / delta.y;
                if (t >= best_t) { best_t = t; hit_axis = 3; hit_coord = cell_max.y + WALL_MARGIN; }
            }

            if (pos.z <= cell_min.z && delta.z > 1e-6) {
                float t = (cell_min.z - pos.z) / delta.z;
                if (t >= best_t) { best_t = t; hit_axis = 4; hit_coord = cell_min.z - WALL_MARGIN; }
            } else if (pos.z >= cell_max.z && delta.z < -1e-6) {
                float t = (cell_max.z - pos.z) / delta.z;
                if (t >= best_t) { best_t = t; hit_axis = 5; hit_coord = cell_max.z + WALL_MARGIN; }
            }

            if (hit_axis >= 0) {
                if (hit_axis <= 1) {
                    next_pos.x = hit_coord; vel.x = -vel.x * 0.12; vel.yz *= 0.94;
                } else if (hit_axis <= 3) {
                    next_pos.y = hit_coord; vel.y = -vel.y * 0.10; vel.xz *= 0.94;
                } else {
                    next_pos.z = hit_coord; vel.z = -vel.z * 0.12; vel.xy *= 0.94;
                }
                resolved = true;
            }
        }

        if (!resolved) {
            float best_dist = 1e9;
            int best_axis = 3;
            vec3 rel = next_pos - cell_min;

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

            if (best_axis == 0) {
                next_pos.x = cell_min.x - WALL_MARGIN; vel.x = min(vel.x, 0.0) * -0.12; vel.yz *= 0.94;
            } else if (best_axis == 1) {
                next_pos.x = cell_max.x + WALL_MARGIN; vel.x = max(vel.x, 0.0) * -0.12; vel.yz *= 0.94;
            } else if (best_axis == 2) {
                next_pos.y = cell_min.y - WALL_MARGIN; vel.y = min(vel.y, 0.0) * -0.10; vel.xz *= 0.94;
            } else if (best_axis == 3) {
                next_pos.y = cell_max.y + WALL_MARGIN; vel.y = max(vel.y, 0.0) * -0.10; vel.xz *= 0.94;
            } else if (best_axis == 4) {
                next_pos.z = cell_min.z - WALL_MARGIN; vel.z = min(vel.z, 0.0) * -0.12; vel.xy *= 0.94;
            } else {
                next_pos.z = cell_max.z + WALL_MARGIN; vel.z = max(vel.z, 0.0) * -0.12; vel.xy *= 0.94;
            }
        }
    }

    if (hit_occ && spd > 6.0) {
        foam = min(1.0, foam + 0.35);
    }

    pos_life[gid].w = life;
    pred_pos[gid].xyz = next_pos;
    vel_foam[gid] = vec4(vel, foam);
}
