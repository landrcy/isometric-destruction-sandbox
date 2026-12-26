#[compute]
#version 450

// Unified 3D Eulerian Navier-Stokes Pyro Fluid Compute Shader
// Supports 5 passes selected by pc.pass_mode:
//   0 = External Forces (Thermal Buoyancy + Wind Shear + Drag + Solid Obstacle Masking)
//   1 = Curl & Vorticity Confinement (Houdini swirling pyro eddies)
//   2 = Velocity Divergence + Combustion Expansion
//   3 = Jacobi Pressure Projection Iteration
//   4 = Pressure Gradient Subtract + Semi-Lagrangian Advection + Combustion + RGBA16F Volume Pack

layout(local_size_x = 4, local_size_y = 4, local_size_z = 4) in;

layout(set = 0, binding = 0, std430) buffer VelocityInBuf {
    vec4 vel_in[]; // xyz = velocity (m/s), w = solid flag (>0.5 = solid)
};

layout(set = 0, binding = 1, std430) buffer VelocityOutBuf {
    vec4 vel_out[];
};

layout(set = 0, binding = 2, std430) buffer ScalarInBuf {
    vec4 scalar_in[]; // r = temp, g = smoke, b = steam, a = dust
};

layout(set = 0, binding = 3, std430) buffer ScalarOutBuf {
    vec4 scalar_out[];
};

layout(set = 0, binding = 4, std430) buffer FuelCurlBuf {
    vec4 fuel_curl[]; // x = fuel_in, y = fuel_out, z = divergence, w = curl_mag
};

layout(set = 0, binding = 5, std430) buffer PressureBuf {
    vec2 pressure_pp[]; // x = pressure_in, y = pressure_out
};

layout(set = 0, binding = 6, std430) buffer CurlVecBuf {
    vec4 curl_vec[]; // xyz = omega = curl(u)
};

layout(set = 0, binding = 7, rgba16f) uniform writeonly image3D u_volume_out;

layout(push_constant, std430) uniform PushConstants {
    ivec4 grid_dims;       // x=Nx, y=Ny, z=Nz, w=pass_mode
    vec4 cell_inv;         // x=1/dx, y=1/dy, z=1/dz, w=dx*dx
    vec4 wind_and_dt;      // xyz=wind_vec, w=dt
    vec4 pyro_params;      // x=vorticity, y=smoke_scale, z=steam_scale, w=pressure_read_slot (0 or 1)
} pc;

int vidx(int x, int y, int z) {
    return (z * pc.grid_dims.y + y) * pc.grid_dims.x + x;
}

bool is_solid_voxel(int idx) {
    return vel_in[idx].w > 0.5;
}

vec4 sample_trilinear_vec4(vec3 pos, bool sample_velocity) {
    int nx = pc.grid_dims.x;
    int ny = pc.grid_dims.y;
    int nz = pc.grid_dims.z;

    vec3 p = clamp(pos, vec3(0.5, 0.0, 0.5), vec3(float(nx) - 1.5, float(ny) - 1.5, float(nz) - 1.5));
    ivec3 i0 = ivec3(floor(p));
    ivec3 i1 = min(i0 + ivec3(1), ivec3(nx - 1, ny - 1, nz - 1));
    vec3 f = p - vec3(i0);

    int id000 = vidx(i0.x, i0.y, i0.z);
    int id100 = vidx(i1.x, i0.y, i0.z);
    int id010 = vidx(i0.x, i1.y, i0.z);
    int id110 = vidx(i1.x, i1.y, i0.z);
    int id001 = vidx(i0.x, i0.y, i1.z);
    int id101 = vidx(i1.x, i0.y, i1.z);
    int id011 = vidx(i0.x, i1.y, i1.z);
    int id111 = vidx(i1.x, i1.y, i1.z);

    vec4 c000 = sample_velocity ? vel_in[id000] : scalar_in[id000];
    vec4 c100 = sample_velocity ? vel_in[id100] : scalar_in[id100];
    vec4 c010 = sample_velocity ? vel_in[id010] : scalar_in[id010];
    vec4 c110 = sample_velocity ? vel_in[id110] : scalar_in[id110];
    vec4 c001 = sample_velocity ? vel_in[id001] : scalar_in[id001];
    vec4 c101 = sample_velocity ? vel_in[id101] : scalar_in[id101];
    vec4 c011 = sample_velocity ? vel_in[id011] : scalar_in[id011];
    vec4 c111 = sample_velocity ? vel_in[id111] : scalar_in[id111];

    vec4 c00 = mix(c000, c100, f.x);
    vec4 c10 = mix(c010, c110, f.x);
    vec4 c01 = mix(c001, c101, f.x);
    vec4 c11 = mix(c011, c111, f.x);
    vec4 c0 = mix(c00, c10, f.y);
    vec4 c1 = mix(c01, c11, f.y);
    return mix(c0, c1, f.z);
}

float sample_trilinear_fuel(vec3 pos) {
    int nx = pc.grid_dims.x;
    int ny = pc.grid_dims.y;
    int nz = pc.grid_dims.z;

    vec3 p = clamp(pos, vec3(0.5, 0.0, 0.5), vec3(float(nx) - 1.5, float(ny) - 1.5, float(nz) - 1.5));
    ivec3 i0 = ivec3(floor(p));
    ivec3 i1 = min(i0 + ivec3(1), ivec3(nx - 1, ny - 1, nz - 1));
    vec3 f = p - vec3(i0);

    float c00 = mix(fuel_curl[vidx(i0.x, i0.y, i0.z)].x, fuel_curl[vidx(i1.x, i0.y, i0.z)].x, f.x);
    float c10 = mix(fuel_curl[vidx(i0.x, i1.y, i0.z)].x, fuel_curl[vidx(i1.x, i1.y, i0.z)].x, f.x);
    float c01 = mix(fuel_curl[vidx(i0.x, i0.y, i1.z)].x, fuel_curl[vidx(i1.x, i0.y, i1.z)].x, f.x);
    float c11 = mix(fuel_curl[vidx(i0.x, i1.y, i1.z)].x, fuel_curl[vidx(i1.x, i1.y, i1.z)].x, f.x);
    return mix(mix(c00, c10, f.y), mix(c01, c11, f.y), f.z);
}

void main() {
    ivec3 gid = ivec3(gl_GlobalInvocationID.xyz);
    int nx = pc.grid_dims.x;
    int ny = pc.grid_dims.y;
    int nz = pc.grid_dims.z;
    if (gid.x >= nx || gid.y >= ny || gid.z >= nz) {
        return;
    }

    int idx = vidx(gid.x, gid.y, gid.z);
    int pass_mode = pc.grid_dims.w;
    float dt = pc.wind_and_dt.w;
    bool solid = is_solid_voxel(idx);
    bool border = (gid.x == 0 || gid.x == nx - 1 || gid.y == ny - 1 || gid.z == 0 || gid.z == nz - 1);

    if (pass_mode == 0) {
        // Pass 0: Thermal buoyancy, wind shear, air drag & solid obstacle zeroing
        vec4 v = vel_in[idx];
        if (solid || border) {
            vel_out[idx] = vec4(0.0, 0.0, 0.0, v.w);
            return;
        }
        vec4 sc = scalar_in[idx]; // r=temp, g=smoke, b=steam, a=dust
        float drag = exp(-0.52 * dt);
        vec3 u = v.xyz * drag;
        float buoy = sc.r * 5.2 + sc.b * 2.85 + sc.g * 0.42 - sc.a * 0.55;
        u.y += buoy * dt;

        float h_wind = clamp((float(gid.y) + 0.5) / 5.5, 0.28, 1.0);
        float wind_pull = clamp(1.65 * h_wind * dt, 0.0, 0.45);
        if (sc.r + sc.g + sc.b + sc.a > 0.01) {
            u.xz += (pc.wind_and_dt.xz - u.xz) * wind_pull;
        }
        vel_out[idx] = vec4(clamp(u, vec3(-36.0, -24.0, -36.0), vec3(36.0)), v.w);
    } else if (pass_mode == 1) {
        // Pass 1: Compute 3D velocity curl for vorticity confinement
        if (solid || border || gid.y == 0) {
            curl_vec[idx] = vec4(0.0);
            fuel_curl[idx].w = 0.0;
            return;
        }
        vec3 half_inv = 0.5 * pc.cell_inv.xyz;
        vec3 vR = vel_in[vidx(gid.x + 1, gid.y, gid.z)].xyz;
        vec3 vL = vel_in[vidx(gid.x - 1, gid.y, gid.z)].xyz;
        vec3 vU = vel_in[vidx(gid.x, gid.y + 1, gid.z)].xyz;
        vec3 vD = vel_in[vidx(gid.x, gid.y - 1, gid.z)].xyz;
        vec3 vF = vel_in[vidx(gid.x, gid.y, gid.z + 1)].xyz;
        vec3 vB = vel_in[vidx(gid.x, gid.y, gid.z - 1)].xyz;

        vec3 omega = vec3(
            (vU.z - vD.z) * half_inv.y - (vF.y - vB.y) * half_inv.z,
            (vF.x - vB.x) * half_inv.z - (vR.z - vL.z) * half_inv.x,
            (vR.y - vL.y) * half_inv.x - (vU.x - vD.x) * half_inv.y
        );
        curl_vec[idx] = vec4(omega, 0.0);
        fuel_curl[idx].w = length(omega);
    } else if (pass_mode == 2) {
        // Pass 2: Apply vorticity confinement & compute velocity divergence
        vec4 v = vel_in[idx];
        if (solid || border || gid.y == 0) {
            vel_out[idx] = vec4(0.0, 0.0, 0.0, v.w);
            fuel_curl[idx].z = 0.0;
            pressure_pp[idx] = vec2(0.0);
            return;
        }
        vec3 half_inv = 0.5 * pc.cell_inv.xyz;
        float gx = (fuel_curl[vidx(gid.x + 1, gid.y, gid.z)].w - fuel_curl[vidx(gid.x - 1, gid.y, gid.z)].w) * half_inv.x;
        float gy = (fuel_curl[vidx(gid.x, gid.y + 1, gid.z)].w - fuel_curl[vidx(gid.x, gid.y - 1, gid.z)].w) * half_inv.y;
        float gz = (fuel_curl[vidx(gid.x, gid.y, gid.z + 1)].w - fuel_curl[vidx(gid.x, gid.y, gid.z - 1)].w) * half_inv.z;
        vec3 n = normalize(vec3(gx, gy, gz) + vec3(1e-5));
        vec3 omega = curl_vec[idx].xyz;

        vec4 sc = scalar_in[idx];
        float local_boost = (sc.r > 0.1 || sc.g > 0.08 || sc.b > 0.08) ? 1.35 : 0.45;
        vec3 u = clamp(v.xyz + cross(n, omega) * (pc.pyro_params.x * local_boost * dt), vec3(-36.0, -24.0, -36.0), vec3(36.0));
        vel_out[idx] = vec4(u, v.w);

        int idR = vidx(gid.x + 1, gid.y, gid.z);
        int idL = vidx(gid.x - 1, gid.y, gid.z);
        int idU = vidx(gid.x, gid.y + 1, gid.z);
        int idD = vidx(gid.x, gid.y - 1, gid.z);
        int idF = vidx(gid.x, gid.y, gid.z + 1);
        int idB = vidx(gid.x, gid.y, gid.z - 1);

        float vxR = is_solid_voxel(idR) ? 0.0 : vel_in[idR].x;
        float vxL = is_solid_voxel(idL) ? 0.0 : vel_in[idL].x;
        float vyU = is_solid_voxel(idU) ? 0.0 : vel_in[idU].y;
        float vyD = (gid.y == 1 || is_solid_voxel(idD)) ? 0.0 : vel_in[idD].y;
        float vzF = is_solid_voxel(idF) ? 0.0 : vel_in[idF].z;
        float vzB = is_solid_voxel(idB) ? 0.0 : vel_in[idB].z;

        float expansion = fuel_curl[idx].x * 0.85;
        fuel_curl[idx].z = -((vxR - vxL) * half_inv.x + (vyU - vyD) * half_inv.y + (vzF - vzB) * half_inv.z) + expansion;
        pressure_pp[idx] *= 0.65;
    } else if (pass_mode == 3) {
        // Pass 3: Jacobi pressure solver iteration (ping-pong via pressure_pp.x / .y)
        bool read_y = pc.pyro_params.w > 0.5;
        if (solid || border || gid.y == 0) {
            if (read_y) {
                pressure_pp[idx].x = 0.0;
            } else {
                pressure_pp[idx].y = 0.0;
            }
            return;
        }
        int idR = vidx(gid.x + 1, gid.y, gid.z);
        int idL = vidx(gid.x - 1, gid.y, gid.z);
        int idU = vidx(gid.x, gid.y + 1, gid.z);
        int idD = vidx(gid.x, gid.y - 1, gid.z);
        int idF = vidx(gid.x, gid.y, gid.z + 1);
        int idB = vidx(gid.x, gid.y, gid.z - 1);

        float pC = read_y ? pressure_pp[idx].y : pressure_pp[idx].x;
        float pR = is_solid_voxel(idR) ? pC : (read_y ? pressure_pp[idR].y : pressure_pp[idR].x);
        float pL = is_solid_voxel(idL) ? pC : (read_y ? pressure_pp[idL].y : pressure_pp[idL].x);
        float pU = is_solid_voxel(idU) ? pC : (read_y ? pressure_pp[idU].y : pressure_pp[idU].x);
        float pD = (gid.y == 1 || is_solid_voxel(idD)) ? pC : (read_y ? pressure_pp[idD].y : pressure_pp[idD].x);
        float pF = is_solid_voxel(idF) ? pC : (read_y ? pressure_pp[idF].y : pressure_pp[idF].x);
        float pB = is_solid_voxel(idB) ? pC : (read_y ? pressure_pp[idB].y : pressure_pp[idB].x);

        float p_next = (pR + pL + pU + pD + pF + pB + fuel_curl[idx].z * pc.cell_inv.w) * (1.0 / 6.0);
        if (read_y) {
            pressure_pp[idx].x = p_next;
        } else {
            pressure_pp[idx].y = p_next;
        }
    } else {
        // Pass 4: Subtract pressure gradient, semi-Lagrangian advection, combustion, cooling & RGBA16F image3D write
        vec4 v = vel_in[idx];
        if (solid || border) {
            vel_out[idx] = vec4(0.0, 0.0, 0.0, v.w);
            scalar_out[idx] = vec4(0.0);
            fuel_curl[idx].y = 0.0;
            imageStore(u_volume_out, gid, vec4(0.0));
            return;
        }

        bool read_y = pc.pyro_params.w > 0.5;
        vec3 u = v.xyz;
        if (gid.y > 0) {
            vec3 half_inv = 0.5 * pc.cell_inv.xyz;
            int idR = vidx(gid.x + 1, gid.y, gid.z);
            int idL = vidx(gid.x - 1, gid.y, gid.z);
            int idU = vidx(gid.x, gid.y + 1, gid.z);
            int idD = vidx(gid.x, gid.y - 1, gid.z);
            int idF = vidx(gid.x, gid.y, gid.z + 1);
            int idB = vidx(gid.x, gid.y, gid.z - 1);

            float pC = read_y ? pressure_pp[idx].y : pressure_pp[idx].x;
            float pR = is_solid_voxel(idR) ? pC : (read_y ? pressure_pp[idR].y : pressure_pp[idR].x);
            float pL = is_solid_voxel(idL) ? pC : (read_y ? pressure_pp[idL].y : pressure_pp[idL].x);
            float pU = is_solid_voxel(idU) ? pC : (read_y ? pressure_pp[idU].y : pressure_pp[idU].x);
            float pD = (gid.y == 1 || is_solid_voxel(idD)) ? pC : (read_y ? pressure_pp[idD].y : pressure_pp[idD].x);
            float pF = is_solid_voxel(idF) ? pC : (read_y ? pressure_pp[idF].y : pressure_pp[idF].x);
            float pB = is_solid_voxel(idB) ? pC : (read_y ? pressure_pp[idB].y : pressure_pp[idB].x);

            u -= vec3((pR - pL) * half_inv.x, (pU - pD) * half_inv.y, (pF - pB) * half_inv.z);
        }

        vec3 back_pos = vec3(gid) - u * (dt * pc.cell_inv.xyz);
        vec3 adv_u = sample_trilinear_vec4(back_pos, true).xyz;
        vec4 sc = sample_trilinear_vec4(back_pos, false);
        float fuel = sample_trilinear_fuel(back_pos);

        float smoke_gen = 0.85 * clamp(pc.pyro_params.y, 0.25, 2.0);
        float steam_cap = 1.95 * clamp(pc.pyro_params.z, 0.25, 1.8);
        if (fuel > 0.004) {
            float burned = fuel * min(1.0, 5.4 * dt);
            fuel -= burned;
            sc.r = min(3.8, sc.r + burned * 1.95);
            sc.g = min(1.70, sc.g + burned * smoke_gen);
        }

        if (sc.r > 0.002) {
            float cooled = (sc.r * 2.25 + sc.r * sc.r * 0.78) * dt;
            if (sc.r > 0.55) {
                sc.g = min(1.70, sc.g + cooled * 0.30 * smoke_gen);
            }
            sc.r = max(0.0, sc.r - cooled);
        }

        sc.g = min(1.70, sc.g * exp(-0.30 * dt));
        sc.b = min(steam_cap, sc.b * exp(-0.52 * dt));
        sc.a = min(1.75, sc.a * exp(-0.28 * dt));

        float edge_fade = (gid.x == 1 || gid.x == nx - 2 || gid.z == 1 || gid.z == nz - 2 || gid.y == ny - 2) ? 0.55 : 1.0;
        sc *= edge_fade;
        fuel *= edge_fade;
        sc *= step(vec4(0.003), sc);

        vel_out[idx] = vec4(clamp(adv_u, vec3(-36.0, -24.0, -36.0), vec3(36.0)), v.w);
        scalar_out[idx] = sc;
        fuel_curl[idx].y = fuel < 0.002 ? 0.0 : fuel;
        imageStore(u_volume_out, gid, sc);
    }
}
