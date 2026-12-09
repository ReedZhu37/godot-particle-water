#[compute]
#version 450
layout(local_size_x = 64) in;

struct Particle { vec4 position; vec4 velocity; }; // velocity.w stores time away from glass still needed to allow pinning.
layout(set = 0, binding = 0, std430) restrict buffer State {
    Particle particles[];
};
layout(set = 0, binding = 1, std430) restrict buffer Prediction { vec4 predicted[]; };
layout(set = 0, binding = 2, std430) restrict buffer Multipliers { float lambda[]; };
layout(set = 0, binding = 3, std430) restrict buffer Displacements { vec4 correction[]; };
layout(set = 0, binding = 4, std430) restrict buffer Heads { uint head[]; };
layout(set = 0, binding = 5, std430) restrict buffer Links { uint link[]; };
layout(set = 0, binding = 6, std430) writeonly restrict buffer Instances { vec4 rows[]; };
// Three transform rows and one custom-data row per cube.
layout(set = 0, binding = 7, std430) writeonly restrict buffer CubeInstances { vec4 render_rows[]; };
layout(set = 0, binding = 8, std430) restrict buffer Grab {
    vec4 ray_origin, ray_direction, local_hit_depth;
    uvec4 picked;
    vec4 stir_origin_radius, stir_direction, stir_acceleration;
    vec4 gravity_direction;
};
struct InterfaceSample { vec4 raw; vec4 normal_delta; vec4 acceleration; };
layout(set = 0, binding = 9, std430) restrict buffer Capillarity { InterfaceSample interface_samples[]; };
struct CollisionBox { vec4 center; vec4 half_size; };
struct Block {
    vec4 rows[4];              // Three transform rows, then linear velocity and half extent.
    vec4 angular_density;
    vec4 hydro;
    vec4 contact_properties;   // Friction, restitution, material index, render slot within the mesh.
    vec4 collision_lo;         // Compound local bounds, then the number of boxes. Zero for cubes.
    vec4 collision_hi;         // Compound local bounds, then the number of occupied buoyancy samples.
    vec4 collision_mass;       // Bounding radius, displaced volume, inverse inertia per unit mass, BodyShape.
    CollisionBox collision_boxes[8];
};
layout(set = 0, binding = 10, std430) restrict buffer Blocks { Block blocks[]; };
layout(set = 0, binding = 11, std430) restrict buffer Contacts { vec4 contacts[]; };
// Alternate solvers borrow the velocity field as scratch between sort and draw.
// DRAW restores the full insertion-order snapshot before any consumer can read it.
layout(set = 0, binding = 12, std430) restrict buffer InsertionOrder { Particle canonical[]; };
layout(set = 0, binding = 13, std430) restrict buffer ParticleIds { uint particle_ids[]; };
layout(set = 0, binding = 14, std430) restrict buffer SortCells { uint next_slot; uint cell_slots[]; };
const uint LAYERS=40u; // 6.4-unit tank at 0.16 units per buoyancy sample.
const uint PROBE_BINS=4u*LAYERS;
struct BlockPartial { uint bins[PROBE_BINS]; vec4 sum; vec4 moment; };
layout(set = 0, binding = 15, std430) restrict buffer BlockPartials { BlockPartial partials[]; };
// Props with their own materials need only the three transform rows.
layout(set = 0, binding = 16, std430) writeonly restrict buffer DuckInstances { vec4 duck_rows[]; };
layout(set = 0, binding = 18, std430) writeonly restrict buffer SwimRingInstances { vec4 ring_rows[]; };
layout(set = 0, binding = 19, std430) writeonly restrict buffer PufferfishInstances { vec4 puffer_rows[]; };
layout(set = 0, binding = 20, std430) writeonly restrict buffer StarfishInstances { vec4 starfish_rows[]; };
layout(set = 0, binding = 21, std430) writeonly restrict buffer CoralInstances { vec4 coral_rows[]; };
layout(set = 0, binding = 22, std430) writeonly restrict buffer SailboatInstances { vec4 sailboat_rows[]; };
// Matches the BodyShape enum.
const int SWIM_RING = 2;
const int PUFFERFISH = 3;
const int STARFISH = 4;
const int CORAL = 5;
const int SAILBOAT = 6;
layout(push_constant, std430) uniform Parameters {
    uvec4 grid_count;    // grid dimensions and number of particles
    vec4 extent_radius;  // tank dimensions and particle collision radius
    vec4 kernel;         // support radius, inverse rest density, dt, lattice spacing
    uvec4 operation;     // pass, live blocks, workgroups per block, glass friction (float bits)
    vec4 flow;           // XSPH blend, cohesion acceleration, glass adhesion, glass drag
    vec4 dynamics;       // gravity, per-step velocity retention, artificial pressure, relaxation
    vec4 block_drag;     // linear, quadratic and angular water resistance, WCSPH sound speed squared
    vec4 capillary;      // sigma/rho, liquid angle, solid extension angle, Wendland support radius
} params;

// Equal-mass pair forces in scene units. Applied once per time step before constraint relaxation.
const uint COHESIVE_DELTA = 10u;
const uint SEED_PREDICTION = 11u;
const uint PICK_CUBE = 12u;
const uint COLLIDE_BLOCKS = 16u, DRAW_BLOCKS = 17u;
const uint COUNT_CELLS = 18u, ALLOCATE_CELLS = 19u, GATHER_PARTICLES = 20u;
const uint SAMPLE_BLOCK_WATER = 21u, SUM_BLOCK_CONTACTS = 22u;
const uint SPH_PROPERTIES = 23u, DIVERGENCE_ERROR = 24u, COMPRESSION_ERROR = 25u,
           SPH_VELOCITY = 26u, COPY_VELOCITY = 27u, EXTERNAL_VELOCITY = 28u,
           ADVECT = 29u, EOS_PRESSURE = 30u, EOS_VELOCITY = 31u;
const uint EMPTY = 0xffffffffu;
const uint PREDICT = 0u, CLEAR_GRID = 1u, BUILD_GRID = 2u, DENSITY = 3u,
           DELTA = 4u, APPLY = 5u, COMMIT = 6u, DRAW = 7u, MOVE_CUBE = 8u, REACT_CUBE = 9u;

ivec3 cell_of(vec3 p) {
    return clamp(ivec3(floor(p / params.kernel.x)), ivec3(0), ivec3(params.grid_count.xyz) - 1);
}
uint cell_index(ivec3 c) {
    return uint(c.x) + params.grid_count.x * (uint(c.y) + params.grid_count.y * uint(c.z));
}
vec3 in_tank(vec3 p) {
    vec3 radius = vec3(params.extent_radius.w);
    return clamp(p, radius, params.extent_radius.xyz - radius);
}

vec3 gravity() { return gravity_direction.xyz * params.dynamics.x; }

vec3 glass_velocity(vec3 p, vec3 v, float dt) {
    // Glass planes in tank coordinates. The upper Y bound is a solver limit, not a pane.
    vec3 lo=1.0-smoothstep(vec3(params.extent_radius.w),vec3(params.kernel.x),p);
    vec3 hi=1.0-smoothstep(vec3(params.extent_radius.w),vec3(params.kernel.x),params.extent_radius.xyz-p);
    hi.y=0.0;
    vec3 wall=lo+hi;
    vec3 tangential=vec3(wall.y+wall.z,wall.x+wall.z,wall.x+wall.y);
    float adhesion=params.capillary.x>0.0 ? 0.0 : params.flow.z;
    return v*exp(-params.flow.w*dt*tangential) + adhesion*dt*(hi-lo);
}

vec3 forced_velocity(vec3 p, vec3 v, float dt) {
    vec3 acceleration = gravity();
    if (stir_origin_radius.w > 0.0) {
        vec3 offset = p - stir_origin_radius.xyz;
        vec3 radial = offset - max(0.0, dot(offset, stir_direction.xyz)) * stir_direction.xyz;
        float distance_ratio = length(radial) / stir_origin_radius.w;
        acceleration += stir_acceleration.xyz * (1.0 - smoothstep(0.0, 1.0, distance_ratio));
    }
    return glass_velocity(p,v+acceleration*dt,dt);
}

vec3 cube_center(uint id) { return vec3(blocks[id].rows[0].w,blocks[id].rows[1].w,blocks[id].rows[2].w); }
mat3 cube_basis(uint id) { return transpose(mat3(blocks[id].rows[0].xyz,blocks[id].rows[1].xyz,blocks[id].rows[2].xyz)); }
vec3 box_extent(mat3 basis,vec3 half_size) {
    return abs(basis[0])*half_size.x + abs(basis[1])*half_size.y + abs(basis[2])*half_size.z;
}
bool has_compound(uint id) { return blocks[id].collision_lo.w > 0.0; }
int box_count(uint id) { return max(1,int(blocks[id].collision_lo.w)); }
vec3 box_center(uint id,int box) { return has_compound(id) ? blocks[id].collision_boxes[box].center.xyz : vec3(0); }
vec3 box_half(uint id,int box) { return has_compound(id) ? blocks[id].collision_boxes[box].half_size.xyz : vec3(blocks[id].rows[3].w); }

void body_bounds(uint id,mat3 basis,out vec3 lo,out vec3 hi) {
    if (!has_compound(id)) {
        float h=blocks[id].rows[3].w;
        hi=(abs(basis[0])+abs(basis[1])+abs(basis[2]))*h;
        lo=-hi;
        return;
    }
    lo=vec3(1e8); hi=-lo;
    for (int box=0;box<box_count(id);++box) {
        vec3 center=basis*box_center(id,box), extent=box_extent(basis,box_half(id,box));
        lo=min(lo,center-extent); hi=max(hi,center+extent);
    }
}

float body_volume(uint id) {
    float edge=2.0*blocks[id].rows[3].w;
    return has_compound(id) ? blocks[id].collision_mass.y : edge*edge*edge;
}

float inverse_inertia(uint id) {
    float h=blocks[id].rows[3].w;
    return has_compound(id) ? blocks[id].collision_mass.z : 1.5/(h*h);
}

bool compound_contains(uint id,vec3 point,float radius) {
    for (int box=0;box<box_count(id);++box) {
        vec3 distance=abs(point-box_center(id,box))-box_half(id,box);
        vec3 outside=max(distance,vec3(0));
        if (radius==0.0 ? all(lessThan(distance,vec3(0))) : dot(outside,outside)<radius*radius)
            return true;
    }
    return false;
}

float ray_box_depth(vec3 origin,vec3 direction,vec3 half_size) {
    float enter = 0.0, leave = 1e8;
    for (int axis=0; axis<3; ++axis) {
        float h=half_size[axis];
        if (abs(direction[axis]) < 1e-6) {
            if (abs(origin[axis]) > h) return 1e8;
        } else {
            float a = (-h-origin[axis])/direction[axis], b = (h-origin[axis])/direction[axis];
            enter = max(enter, min(a,b));
            leave = min(leave, max(a,b));
        }
    }
    if (enter > leave || leave <= 0.0) return 1e8;
    return enter > 0.0 ? enter : leave;
}

// Test the collision parts in the body's local frame and keep the nearest hit.
void test_pick(uint id) {
    mat3 inverse_basis = transpose(cube_basis(id));
    vec3 origin = inverse_basis * (ray_origin.xyz - cube_center(id));
    vec3 direction = inverse_basis * ray_direction.xyz;
    float depth=1e8;
    for (int box=0;box<box_count(id);++box)
        depth=min(depth,ray_box_depth(origin-box_center(id,box),direction,box_half(id,box)));
    if (depth>=1e8) return;
    if (local_hit_depth.w > 0.0 && depth >= local_hit_depth.w) return;
    picked.x = id;
    local_hit_depth = vec4(origin + depth*direction, depth);
}

void pull_grab(vec3 center, mat3 basis, float inv_inertia, float density, float dt, inout vec3 v, inout vec3 omega) {
    if (local_hit_depth.w <= 0.0) return;
    vec3 target = ray_origin.xyz + local_hit_depth.w * ray_direction.xyz;
    target = clamp(target, vec3(0), params.extent_radius.xyz + vec3(0,1.6,0));
    vec3 arm = basis * local_hit_depth.xyz;
    vec3 point_velocity = v + cross(omega, arm);
    float frequency = clamp(12.0 * pow(density, -0.25), 7.0, 16.0);
    vec3 acceleration = frequency*frequency*(target-center-arm) - 2.0*frequency*point_velocity;
    // A point impulse accelerates both the centre and the rotating arm. Invert its effective mass.
    vec3 impulse = dt * (acceleration + inv_inertia*dot(arm,acceleration)*arm) /
                   (1.0 + inv_inertia*dot(arm,arm));
    impulse *= min(1.0, 85.0*dt/max(length(impulse), 1e-6));
    v += impulse;
    omega += inv_inertia * cross(arm,impulse);
}

mat3 advance_basis(mat3 basis,vec3 omega,float dt) {
    float speed=length(omega);
    if (speed < 1e-7) return basis;
    vec3 n=omega/speed;
    float cs=cos(speed*dt), sn=sin(speed*dt);
    for (int i=0;i<2;++i) {
        vec3 a=basis[i];
        basis[i]=cs*a+sn*cross(n,a)+(1.0-cs)*dot(n,a)*n;
    }
    basis[0]=normalize(basis[0]);
    basis[1]=normalize(basis[1]-basis[0]*dot(basis[0],basis[1]));
    basis[2]=cross(basis[0],basis[1]);
    return basis;
}

// Four local water columns. Probe dimensions are fixed in world units.
// Ignore isolated spray. Sampling beside the box keeps the displaced cavity out of the estimate.
const float layer_height=0.16;
shared uint bins[PROBE_BINS];
shared vec4 water_motion[64], forces[64], moments[64];
shared float surface[4];

vec2 probe_xz(uint probe,vec3 c,vec3 extent) {
    vec2 side=vec2((probe&1u)==0u?-1.0:1.0,(probe&2u)==0u?-1.0:1.0);
    vec2 reach=extent.xz+0.17;
    return clamp(c.xz+side*reach,vec2(0.25),params.extent_radius.xz-0.25);
}

void reduce_flow(uint lane,vec4 sum) {
    water_motion[lane]=sum;
    barrier();
    for (uint stride=32u;stride>0u;stride>>=1u) {
        if (lane<stride) water_motion[lane]+=water_motion[lane+stride];
        barrier();
    }
}

// Each workgroup reads a disjoint stripe of particles for one block.
void sample_block_water(uint id,uint group,uint lane) {
    uint groups=params.operation.z;
    uint slot=id*groups+group;
    vec3 lo,hi;
    body_bounds(id,cube_basis(id),lo,hi);
    vec3 c=cube_center(id)+(lo+hi)*0.5, extent=(hi-lo)*0.5;
    for (uint k=lane;k<PROBE_BINS;k+=64u) bins[k]=0u;
    barrier();
    vec2 probes[4];
    for (uint s=0u;s<4u;++s) probes[s]=probe_xz(s,c,extent);
    vec4 local_flow=vec4(0);
    for (uint i=group*64u+lane;i<params.grid_count.w;i+=64u*groups) {
        vec3 p=particles[i].position.xyz;
        vec2 delta=p.xz-c.xz;
        if (any(greaterThan(abs(delta),extent.xz+0.65))) continue;
        uint bin=min(uint(p.y/layer_height),LAYERS-1u);
        for (uint k=0u;k<4u;++k) {
            vec2 d=p.xz-probes[k];
            if (dot(d,d)<0.38*0.38) atomicAdd(bins[k*LAYERS+bin],1u);
        }
        float dist=length(max(abs(p-c)-extent,vec3(0)));
        float weight=max(0.0,1.0-dist/params.kernel.x);
        local_flow+=vec4(particles[i].velocity.xyz,1)*weight;
    }
    reduce_flow(lane,local_flow);
    for(uint k=lane;k<PROBE_BINS;k+=64u) partials[slot].bins[k]=bins[k];
    if(lane==0u) partials[slot].sum=water_motion[0];
}

// Sum the integer histograms before applying the original water-column fill threshold.
void collect_block_water(uint id,uint lane) {
    uint groups=params.operation.z, first=id*groups;
    for(uint k=lane;k<PROBE_BINS;k+=64u) {
        uint hits=0u;
        for(uint g=0u;g<groups;g++) hits+=partials[first+g].bins[k];
        bins[k]=hits;
    }
    vec4 flow=vec4(0);
    for(uint g=lane;g<groups;g+=64u) flow+=partials[first+g].sum;
    reduce_flow(lane,flow);
    if (lane<4u) {
        float height=0.0;
        float spacing=params.kernel.w;
        float fill_per_hit=spacing*spacing*spacing/(3.14159*0.38*0.38*layer_height);
        for (uint j=0u;j<LAYERS;++j) {
            float fill=float(bins[lane*LAYERS+j])*fill_per_hit;
            if (fill>=0.20 && (j==0u || float(bins[lane*LAYERS+j-1u])*fill_per_hit>=0.20))
                height=(float(j)+clamp(fill/0.85,0.2,1.0))*layer_height;
        }
        surface[lane]=height;
    }
    barrier();
}

void wall_impulse(vec3 r,vec3 n,float inv_inertia,vec2 material,inout vec3 v,inout vec3 omega) {
    vec3 relative=v+cross(omega,r);
    float inward=dot(relative,n);
    if (inward>=0.0) return;
    vec3 lever=cross(r,n);
    float bounce=inward < -0.8 ? material.y : 0.0;
    float j=-(1.0+bounce)*inward/(1.0+inv_inertia*dot(lever,lever));
    v+=j*n; omega+=inv_inertia*j*lever;
    relative=v+cross(omega,r);
    vec3 tangential=relative-dot(relative,n)*n;
    float speed=length(tangential);
    if (speed<1e-6) return;
    vec3 t=tangential/speed, arm=cross(r,t);
    float friction=min(material.x*j,speed/(1.0+inv_inertia*dot(arm,arm)));
    v-=friction*t; omega-=inv_inertia*friction*arm;
}

void collide_tank(uint id,mat3 basis,vec3 lo,vec3 hi,vec2 material,inout vec3 c,inout vec3 v,inout vec3 omega) {
    vec3 tank=params.extent_radius.xyz;
    c=max(c,-lo); c.xz=min(c.xz,tank.xz-hi.xz);
    if (all(greaterThan(c+lo,vec3(0.002))) && all(lessThan(c.xz+hi.xz,tank.xz-0.002))) return;
    float inv_inertia=inverse_inertia(id);
    // Solve normal and friction impulses at touching corners, with an open top.
    for (int sweep=0;sweep<3;++sweep) for (int box=0;box<box_count(id);++box) {
        vec3 center=box_center(id,box), half_size=box_half(id,box);
        for (int i=0;i<8;++i) {
            vec3 signs=vec3((i&1)==0?-1:1,(i&2)==0?-1:1,(i&4)==0?-1:1);
            vec3 r=basis*(center+half_size*signs), q=c+r;
            if(q.y<0.002) wall_impulse(r,vec3(0,1,0),inv_inertia,material,v,omega);
            if(q.x<0.002) wall_impulse(r,vec3(1,0,0),inv_inertia,material,v,omega);
            if(q.x>tank.x-0.002) wall_impulse(r,vec3(-1,0,0),inv_inertia,material,v,omega);
            if(q.z<0.002) wall_impulse(r,vec3(0,0,1),inv_inertia,material,v,omega);
            if(q.z>tank.z-0.002) wall_impulse(r,vec3(0,0,-1),inv_inertia,material,v,omega);
        }
    }
}

void reduce_load(uint lane,vec4 force,vec4 moment) {
    forces[lane]=force;
    moments[lane]=moment;
    barrier();
    for (uint stride=32u;stride>0u;stride>>=1u) {
        if (lane<stride) { forces[lane]+=forces[lane+stride]; moments[lane]+=moments[lane+stride]; }
        barrier();
    }
}

void move_cube(uint id,uint lane) {
    float dt=params.kernel.z,h=blocks[id].rows[3].w, density=blocks[id].angular_density.w;
    vec3 c=cube_center(id), v=blocks[id].rows[3].xyz, omega=blocks[id].angular_density.xyz;
    mat3 basis=cube_basis(id);
    vec3 lo,hi;
    body_bounds(id,basis,lo,hi);
    vec3 probe_center=c+(lo+hi)*0.5, extent=(hi-lo)*0.5;
    collect_block_water(id,lane);
    // 4x4x4 equal-volume samples integrate displaced volume and its moment about the centre of mass.
    vec3 sample_index=vec3(lane%4u,(lane/4u)%4u,lane/16u);
    bool compound=has_compound(id);
    vec3 local=compound ? mix(blocks[id].collision_lo.xyz,blocks[id].collision_hi.xyz,(sample_index+0.5)*0.25)
                        : (sample_index-1.5)*(0.5*h);
    bool occupied=!compound || compound_contains(id,local,0.0);
    vec3 arm=basis*local;
    vec3 point=c+arm;
    vec2 probe_lo=probe_xz(0u,probe_center,extent), probe_hi=probe_xz(3u,probe_center,extent);
    vec2 uv=clamp((point.xz-probe_lo)/max(probe_hi-probe_lo,vec2(1e-4)),vec2(0),vec2(1));
    float level=mix(mix(surface[0],surface[1],uv.x),mix(surface[2],surface[3],uv.x),uv.y);
    float wet=occupied && level>0.0 ? clamp(0.5+(level-point.y)/(0.5*extent.y),0.0,1.0) : 0.0;
    vec3 flow=water_motion[0].xyz/max(water_motion[0].w,1.0);
    vec3 slip=flow-v-cross(omega,arm);
    vec3 acceleration=wet/density*(-gravity()+(params.block_drag.x+params.block_drag.y*length(slip))*slip);
    reduce_load(lane,vec4(acceleration,wet),vec4(cross(arm,acceleration),level));
    if (lane==0u) {
        float samples=compound ? blocks[id].collision_hi.w : 64.0;
        float inv_inertia=inverse_inertia(id);
        float fraction=forces[0].w/samples;
        v+=dt*(gravity()+forces[0].xyz/samples);
        omega+=dt*inv_inertia*moments[0].xyz/samples;
        if (picked.x == id) pull_grab(c,basis,inv_inertia,density,dt,v,omega);
        omega*=exp(-dt*(0.04+params.block_drag.z*fraction));
        basis=advance_basis(basis,omega,dt);
        c+=dt*v;
        body_bounds(id,basis,lo,hi);
        collide_tank(id,basis,lo,hi,blocks[id].contact_properties.xy,c,v,omega);
        mat3 row=transpose(basis);
        blocks[id].rows[0]=vec4(row[0],c.x); blocks[id].rows[1]=vec4(row[1],c.y); blocks[id].rows[2]=vec4(row[2],c.z);
        blocks[id].rows[3].xyz=v; blocks[id].angular_density.xyz=omega;
        blocks[id].hydro=vec4(fraction,moments[0].w/64.0,c.y+lo.y,0);
    }
}

// A separating-axis test on both boxes' face normals and the nine edge cross products.
bool test_axis(vec3 axis,vec3 delta,mat3 a,mat3 b,vec3 ha,vec3 hb,inout float depth,inout vec3 normal) {
    float squared=dot(axis,axis);
    if(squared<1e-8) return true;
    axis*=inversesqrt(squared);
    float distance=dot(delta,axis);
    float overlap=dot(ha,abs(transpose(a)*axis))+dot(hb,abs(transpose(b)*axis))-abs(distance);
    if(overlap < -0.0003) return false;
    if(overlap < depth) {
        depth=overlap;
        normal=distance<0.0 ? -axis : axis;
    }
    return true;
}

bool box_contact(vec3 delta,mat3 a,mat3 b,vec3 ha,vec3 hb,out float depth,out vec3 n) {
    n=vec3(0,1,0);
    depth=1e8;
    for(int k=0;k<3;k++) {
        int axis=(k+1)%3; // Prefer vertical separation when identical boxes share a centre.
        if(!test_axis(a[axis],delta,a,b,ha,hb,depth,n) ||
           !test_axis(b[axis],delta,a,b,ha,hb,depth,n)) return false;
    }
    for(int k=0;k<3;k++) for(int l=0;l<3;l++)
        if(!test_axis(cross(a[k],b[l]),delta,a,b,ha,hb,depth,n)) return false;
    return true;
}

// Point on the supporting face, edge or vertex nearest the opposing contact feature.
vec3 support_point(vec3 c,mat3 basis,vec3 h,vec3 normal,vec3 reference) {
    vec3 direction=transpose(basis)*normal;
    vec3 point=clamp(transpose(basis)*(reference-c),vec3(-h),vec3(h));
    for(int k=0;k<3;k++) if(abs(direction[k])>0.0005) point[k]=sign(direction[k])*h[k];
    return c+basis*point;
}

float contact_mass(vec3 arm,vec3 dir,float inv_mass,float inv_inertia) {
    vec3 lever=cross(arm,dir);
    return inv_mass + inv_inertia*dot(lever,lever);
}

void store_motion(uint id,vec3 c,vec3 v,vec3 omega) {
    blocks[id].rows[0].w=c.x; blocks[id].rows[1].w=c.y; blocks[id].rows[2].w=c.z;
    blocks[id].rows[3].xyz=v;
    blocks[id].angular_density.xyz=omega;
}

// Maximum translation along dir before a box meets the floor or a side of the open tank.
float translation_room(vec3 c,vec3 lo,vec3 hi,vec3 dir) {
    float room=1e8;
    for(int k=0;k<3;k++) {
        if(dir[k]<-1e-6) room=min(room,(-lo[k]-c[k])/dir[k]);
        if(k!=1 && dir[k]>1e-6) room=min(room,(params.extent_radius[k]-hi[k]-c[k])/dir[k]);
    }
    return max(room,0.0);
}

bool resolve_pair(uint i,uint j) {
    vec3 ca=cube_center(i),cb=cube_center(j);
    float radius_a=has_compound(i) ? blocks[i].collision_mass.x : 1.733*blocks[i].rows[3].w;
    float radius_b=has_compound(j) ? blocks[j].collision_mass.x : 1.733*blocks[j].rows[3].w;
    if(distance(ca,cb)>radius_a+radius_b+0.0003) return false;
    mat3 a=cube_basis(i),b=cube_basis(j);
    vec3 n, contact_a, contact_b, ha, hb;
    float depth=-1e8;
    for (int ai=0;ai<box_count(i);++ai) for (int bi=0;bi<box_count(j);++bi) {
        vec3 ac=ca+a*box_center(i,ai), bc=cb+b*box_center(j,bi);
        vec3 ah=box_half(i,ai), bh=box_half(j,bi);
        float overlap; vec3 normal;
        if (distance(ac,bc)>length(ah)+length(bh)+0.0003 ||
            !box_contact(bc-ac,a,b,ah,bh,overlap,normal) || overlap<=depth) continue;
        depth=overlap; n=normal;
        contact_a=ac; contact_b=bc; ha=ah; hb=bh;
    }
    if (depth==-1e8) return false;

    vec3 lo_a,hi_a,lo_b,hi_b;
    body_bounds(i,a,lo_a,hi_a); body_bounds(j,b,lo_b,hi_b);
    float room_a=translation_room(ca,lo_a,hi_a,-n),room_b=translation_room(cb,lo_b,hi_b,n);
    if(room_a+room_b+0.0001<depth) {
        // If a wall blocks the contact normal, use an axis with sufficient translation room.
        vec3 delta=contact_b-contact_a, ea=box_extent(a,ha), eb=box_extent(b,hb);
        float alternate_depth=1e8;
        for(int k=0;k<3;k++) {
            vec3 axis=vec3(0); axis[k]=delta[k]<0.0 ? -1.0 : 1.0;
            float overlap=ea[k]+eb[k]-abs(delta[k]);
            float ra_limit=translation_room(ca,lo_a,hi_a,-axis), rb_limit=translation_room(cb,lo_b,hi_b,axis);
            if(overlap<alternate_depth && ra_limit+rb_limit>=overlap) {
                alternate_depth=overlap; n=axis; room_a=ra_limit; room_b=rb_limit;
            }
        }
        if (alternate_depth<1e8) depth=alternate_depth;
    }
    vec3 pa=support_point(contact_a,a,ha,n,(contact_a+contact_b)*0.5);
    vec3 pb=support_point(contact_b,b,hb,-n,pa);
    pa=support_point(contact_a,a,ha,n,pb);
    vec3 point=(pa+pb)*0.5, ra=point-ca, rb=point-cb;
    float ma=1.0/(blocks[i].angular_density.w*body_volume(i));
    float mb=1.0/(blocks[j].angular_density.w*body_volume(j));
    float ia=ma*inverse_inertia(i), ib=mb*inverse_inertia(j);
    vec3 va=blocks[i].rows[3].xyz, vb=blocks[j].rows[3].xyz;
    vec3 wa=blocks[i].angular_density.xyz, wb=blocks[j].angular_density.xyz;
    vec2 mat_a=blocks[i].contact_properties.xy, mat_b=blocks[j].contact_properties.xy;
    vec3 relative=vb+cross(wb,rb)-va-cross(wa,ra);
    float vn=dot(relative,n);
    if(vn<0.0) {
        float bounce=vn < -0.8 ? min(mat_a.y,mat_b.y) : 0.0;
        float jn=-(1.0+bounce)*vn/(contact_mass(ra,n,ma,ia)+contact_mass(rb,n,mb,ib));
        vec3 impulse=jn*n;
        va-=ma*impulse; vb+=mb*impulse;
        wa-=ia*cross(ra,impulse); wb+=ib*cross(rb,impulse);
        relative=vb+cross(wb,rb)-va-cross(wa,ra);
        vec3 tangent=relative-dot(relative,n)*n;
        float speed=length(tangent);
        if(speed>1e-6) {
            tangent/=speed;
            float jt=min(sqrt(mat_a.x*mat_b.x)*jn,speed/(contact_mass(ra,tangent,ma,ia)+contact_mass(rb,tangent,mb,ib)));
            vec3 friction=-jt*tangent;
            va-=ma*friction; vb+=mb*friction;
            wa-=ia*cross(ra,friction); wb+=ib*cross(rb,friction);
        }
    }
    float shift=clamp(depth-0.0001,0.0,room_a+room_b);
    float move_a=clamp(shift*ma/(ma+mb),max(0.0,shift-room_b),min(shift,room_a));
    ca-=n*move_a; cb+=n*(shift-move_a);
    collide_tank(i,a,lo_a,hi_a,mat_a,ca,va,wa);
    collide_tank(j,b,lo_b,hi_b,mat_b,cb,vb,wb);
    store_motion(i,ca,va,wa);
    store_motion(j,cb,vb,wb);
    return true;
}

// Sequential impulses: contacts sharing a body see each other's updated velocities.
void collide_blocks() {
    for(int sweep=0;sweep<5;sweep++) {
        bool touched=false;
        for(uint j=1;j<params.operation.y;j++)
        for(uint i=0;i<j;i++) {
            if(resolve_pair(i,j)) touched=true;
        }
        if(!touched) break;
    }
}

// Find the closest point on one separating plane while respecting the tank bounds.
vec3 exit_face(vec3 p,vec3 c,vec3 n,float distance,out bool ok) {
    vec3 q=p, dir=n, lo=vec3(params.extent_radius.w), hi=params.extent_radius.xyz-lo;
    ok=false;
    for (int iter=0;iter<4;++iter) {
        float gap=distance-dot(q-c,n);
        if(gap<1e-6){ok=true;break;}
        float rate=dot(dir,n);
        if(rate<1e-7) break;
        float travel=gap/rate; int blocked=-1;
        for(int k=0;k<3;++k) {
            if(abs(dir[k])<1e-7) continue;
            float stop=((dir[k]>0.0?hi[k]:lo[k])-q[k])/dir[k];
            if(stop<travel){travel=max(stop,0.0); blocked=k;}
        }
        q=clamp(q+dir*travel,lo,hi);
        if(blocked<0){ok=true;break;}
        dir[blocked]=0.0;
    }
    return q-p;
}

vec3 compound_separation(uint id,vec3 p,vec3 c,float radius) {
    float reach=blocks[id].collision_mass.x+radius;
    if (dot(p-c,p-c)>reach*reach) return vec3(0);
    mat3 basis=cube_basis(id), inverse_basis=transpose(basis);
    vec3 local=inverse_basis*(p-c);
    if (any(lessThan(local,blocks[id].collision_lo.xyz-radius)) ||
        any(greaterThan(local,blocks[id].collision_hi.xyz+radius))) return vec3(0);
    if (!compound_contains(id,local,radius)) return vec3(0);

    float skin=radius+1e-5, shortest=1e10;
    vec3 best=vec3(0), lo=vec3(radius), hi=params.extent_radius.xyz-lo;
    for (int box=0;box<box_count(id);++box) {
        vec3 center=box_center(id,box), half_size=box_half(id,box);
        vec3 relative=local-center, offset=relative-clamp(relative,-half_size,half_size);
        float d2=dot(offset,offset);
        if (d2<1e-10 || d2>=radius*radius) continue;
        vec3 shift=offset*(skin*inversesqrt(d2)-1.0), q=p+basis*shift;
        float length_sq=dot(shift,shift);
        if (length_sq<shortest && all(greaterThanEqual(q,lo)) && all(lessThanEqual(q,hi)) &&
            !compound_contains(id,local+shift,radius)) {
            shortest=length_sq;
            best=q-p;
        }
    }
    if (shortest<1e10) return best;

    // At a seam or next to glass, choose a plane exit that clears every overlapping part.
    for (int box=0;box<box_count(id);++box) {
        vec3 center=box_center(id,box), half_size=box_half(id,box);
        for (int axis=0;axis<3;++axis) for (int side=-1;side<=1;side+=2) {
            float gap=half_size[axis]+skin-float(side)*(local[axis]-center[axis]);
            if (gap<=0.0 || gap*gap>=shortest) continue;
            bool ok;
            vec3 shift=exit_face(p,c+basis*center,float(side)*basis[axis],half_size[axis]+skin,ok);
            float length_sq=dot(shift,shift);
            if (ok && length_sq<shortest && !compound_contains(id,local+inverse_basis*shift,radius)) {
                shortest=length_sq;
                best=shift;
            }
        }
    }
    return best;
}

vec3 body_separation(uint id,vec3 p) {
    float h=blocks[id].rows[3].w,radius=params.extent_radius.w;
    if (h==0.0) return vec3(0);
    vec3 c=cube_center(id);
    if (has_compound(id)) return compound_separation(id,p,c,radius);
    if (any(greaterThan(abs(p-c),vec3(1.733*h+radius)))) return vec3(0);
    mat3 basis=cube_basis(id);
    vec3 local=transpose(basis)*(p-c);
    vec3 offset=basis*(local-clamp(local,vec3(-h),vec3(h)));
    float d2=dot(offset,offset);
    if(d2>=radius*radius) return vec3(0);
    if(d2>1e-10) {
        vec3 shift=offset*(radius*inversesqrt(d2)-1.0), q=p+shift;
        if(all(greaterThanEqual(q,vec3(radius))) && all(lessThanEqual(q,params.extent_radius.xyz-radius))) return shift;
    }
    vec3 best=vec3(0); float shortest=1e10;
    for(int k=0;k<3;++k) for(int s=-1;s<=1;s+=2) {
        bool ok; vec3 shift=exit_face(p,c,float(s)*basis[k],h+radius,ok);
        float d=dot(shift,shift);
        if(ok && d<shortest) { shortest=d; best=shift; }
    }
    return best;
}

void sum_block_contacts(uint id,uint group,uint lane) {
    uint count=params.grid_count.w, groups=params.operation.z;
    vec3 c=cube_center(id),v=blocks[id].rows[3].xyz,omega=blocks[id].angular_density.xyz;
    vec4 sum=vec4(0); vec3 torque=vec3(0);
    for(uint j=group*64u+lane;j<count;j+=64u*groups) {
        vec3 impulse=contacts[id*count+j].xyz;
        float magnitude=length(impulse);
        if(magnitude<1e-5) continue;
        vec3 n=impulse/magnitude, arm=particles[j].position.xyz-c;
        // Hydrostatics already supports resting contact. Transfer the closing-speed part of impact.
        float closing=dot(v+cross(omega,arm)-(particles[j].velocity.xyz-impulse),n);
        vec3 impact=min(magnitude,max(0.0,closing-0.20))*n;
        sum.xyz+=impact; sum.w+=min(1.0,length(impact));
        torque+=cross(arm,impact);
    }
    reduce_load(lane,sum,vec4(torque,0));
    if(lane==0u) {
        uint slot=id*groups+group;
        partials[slot].sum=forces[0];
        partials[slot].moment=moments[0];
    }
}

void react_cube(uint id,uint lane) {
    uint groups=params.operation.z, first=id*groups;
    vec4 sum=vec4(0), moment=vec4(0);
    for(uint g=lane;g<groups;g+=64u) {
        sum+=partials[first+g].sum;
        moment+=partials[first+g].moment;
    }
    reduce_load(lane,sum,moment);
    if(lane==0u) {
        float spacing=params.kernel.w;
        float effective_mass=blocks[id].angular_density.w*body_volume(id)/(spacing*spacing*spacing)+forces[0].w;
        blocks[id].rows[3].xyz-=forces[0].xyz/effective_mass;
        blocks[id].angular_density.xyz-=inverse_inertia(id)*moments[0].xyz/effective_mass;
    }
}

// Integral of normalized Poly6 over the portion of its support inside a solid half-space.
// The six planar contributions approximate the missing fluid near the box edges and corners.
void wall_support(float distance_to_wall, vec3 inward, inout float fraction, inout vec3 gradient) {
    float s = distance_to_wall / params.kernel.x;
    if (s >= 1.0) return;
    float s2 = s*s;
    float integral = s*(1.0+s2*(-4.0/3.0+s2*(6.0/5.0+s2*(-4.0/7.0+s2/9.0))));
    fraction += max(0.0, 0.5 - (315.0/256.0)*integral);
    float b = 1.0 - s2;
    gradient -= inward * ((315.0/256.0) * b*b*b*b / params.kernel.x);
}

void tank_support(vec3 p, out float fraction, out vec3 gradient) {
    fraction=0.0;
    gradient=vec3(0.0);
    vec3 far_wall=params.extent_radius.xyz-p;
    wall_support(p.x, vec3(1,0,0), fraction, gradient);
    wall_support(p.y, vec3(0,1,0), fraction, gradient);
    wall_support(p.z, vec3(0,0,1), fraction, gradient);
    wall_support(far_wall.x, vec3(-1,0,0), fraction, gradient);
    wall_support(far_wall.y, vec3(0,-1,0), fraction, gradient);
    wall_support(far_wall.z, vec3(0,0,-1), fraction, gradient);
}

// Position Based Fluids: Poly6 for density, Spiky gradient for constraint forces.
// All kernels are divided by Poly6(0). The rest density uses the same normalization.
void solve(uint i, bool density_pass) {
    vec3 p = predicted[i].xyz;
    ivec3 cell = cell_of(p);
    ivec3 lo = max(cell - 1, ivec3(0));
    ivec3 hi = min(cell + 1, ivec3(params.grid_count.xyz) - 1);
    float h = params.kernel.x, inv_rest = params.kernel.y;
    float density = 1.0, gradient_sum_sq = 0.0;
    vec3 gradient_sum = vec3(0.0), shift = vec3(0.0);
    vec3 transport = vec3(0.0);
    float own_lambda = 0.0;
    if (!density_pass) own_lambda = lambda[i];
    for (int z = lo.z; z <= hi.z; ++z)
    for (int y = lo.y; y <= hi.y; ++y)
    for (int x = lo.x; x <= hi.x; ++x) {
        uint j = head[cell_index(ivec3(x,y,z))];
        while (j != EMPTY) {
            vec3 d = p - predicted[j].xyz;
            float r2 = dot(d,d);
            if (j != i && r2 < h*h) {
                float q = sqrt(max(r2, 1e-12)) / h;
                float t = 1.0 - r2 / (h*h);
                float w = t*t*t;
                vec3 grad = (-9.142857 * inv_rest / h) * (1.0-q)*(1.0-q)
                            * d * inversesqrt(max(r2, 1e-12));
                if (density_pass) {
                    density += w;
                    gradient_sum += grad;
                    gradient_sum_sq += dot(grad,grad);
                } else {
                    float ratio = w / 0.753571; // Poly6 at 0.3h
                    // Lambda has units of length squared with this kernel normalization.
                    float tensile = -params.dynamics.z * h*h * ratio*ratio*ratio*ratio;
                    shift += (own_lambda + lambda[j] + tensile) * grad;
                    if (params.operation.x == COHESIVE_DELTA) {
                        // Akinci's compact cohesion kernel, scaled to unit peak at q=1/2.
                        // Its inner branch repels very close pairs; its outer branch attracts.
                        float a = 4.0*q*(1.0-q);
                        float strength = a*a*a;
                        if (q<0.5) strength=2.0*strength-1.0;
                        float dt=params.kernel.z;
                        if(params.capillary.x==0.0)
                            transport -= dt*dt*params.flow.y*strength*d*inversesqrt(max(r2,1e-12));
                        transport += dt*params.flow.x*w*inv_rest*(particles[j].velocity.xyz-particles[i].velocity.xyz);
                    }
                }
            }
            j = link[j];
        }
    }
    float wall_fraction;
    vec3 wall_gradient;
    tank_support(p,wall_fraction,wall_gradient);
    if (density_pass) {
        gradient_sum += wall_gradient;
        float relative_density = density * inv_rest + wall_fraction;
        correction[i].w = relative_density;
        float compression = max(relative_density - 1.0, 0.0);
        lambda[i] = -compression / (gradient_sum_sq + dot(gradient_sum,gradient_sum) + params.dynamics.w/(h*h));
    } else {
        if(params.operation.x==COHESIVE_DELTA && params.capillary.x>0.0)
            transport+=params.kernel.z*params.kernel.z*interface_samples[i].acceleration.xyz;
        shift += own_lambda * wall_gradient + transport;
        float limit = 0.3 * params.kernel.w;
        correction[i].xyz = shift * min(1.0, limit / max(length(shift), 1e-8));
    }
}

// DFSPH projects velocities at fixed particle positions. Using the derivative of
// the density kernel keeps the density rate and pressure correction consistent.
void sph_pass(uint i, uint pass) {
    vec3 p=predicted[i].xyz;
    vec3 v=particles[i].velocity.xyz;
    float h=params.kernel.x, inv_h2=1.0/(h*h), inv_rest=params.kernel.y, dt=params.kernel.z;
    ivec3 cell=cell_of(p);
    ivec3 lo=max(cell-1,ivec3(0)), hi=min(cell+1,ivec3(params.grid_count.xyz)-1);
    float density=inv_rest, squared_gradients=0.0, rate=0.0;
    float own=0.0;
    if (pass==SPH_VELOCITY || pass==EOS_VELOCITY) own=lambda[i];
    vec3 gradient_sum=vec3(0.0), change=vec3(0.0), transport=vec3(0.0);
    for (int z=lo.z; z<=hi.z; ++z)
    for (int y=lo.y; y<=hi.y; ++y)
    for (int x=lo.x; x<=hi.x; ++x) {
        uint j=head[cell_index(ivec3(x,y,z))];
        while (j!=EMPTY) {
            vec3 d=p-predicted[j].xyz;
            float r2=dot(d,d);
            float t=1.0-r2*inv_h2;
            if (j!=i && t>0.0) {
                float w=t*t*t*inv_rest;
                vec3 gradient=(-6.0*inv_h2*inv_rest*t*t)*d;
                if (pass==SPH_PROPERTIES) {
                    density+=w;
                    gradient_sum+=gradient;
                    squared_gradients+=dot(gradient,gradient);
                }
                if (pass==DIVERGENCE_ERROR || pass==COMPRESSION_ERROR)
                    rate+=dot(gradient,v-particles[j].velocity.xyz);
                if (pass==SPH_VELOCITY || pass==EOS_VELOCITY)
                    change+=(own+lambda[j])*gradient;
                if (pass==EXTERNAL_VELOCITY || pass==EOS_VELOCITY) {
                    transport+=params.flow.x*w*(particles[j].velocity.xyz-v);
                    if (params.capillary.x==0.0) {
                        float q=sqrt(r2)*sqrt(inv_h2);
                        float a=4.0*q*(1.0-q);
                        float strength=a*a*a;
                        if (q<0.5) strength=2.0*strength-1.0;
                        transport-=params.flow.y*strength*d*inversesqrt(max(r2,1e-12));
                    }
                }
            }
            j=link[j];
        }
    }
    float wall_fraction;
    vec3 wall_gradient;
    tank_support(p,wall_fraction,wall_gradient);
    if (pass==SPH_PROPERTIES) {
        gradient_sum+=wall_gradient;
        float denominator=squared_gradients+dot(gradient_sum,gradient_sum);
        correction[i]=vec4(denominator>1e-5 ? 0.55/denominator : 0.0,0,0,density+wall_fraction);
    } else if (pass==DIVERGENCE_ERROR || pass==COMPRESSION_ERROR) {
        rate+=dot(wall_gradient,v);
        vec4 properties=correction[i];
        // Sparse free-surface samples give an unreliable divergence estimate.
        float error=pass==COMPRESSION_ERROR ? rate+(properties.w-1.0)/dt
                   : (properties.w>=0.8 ? rate : 0.0);
        lambda[i]=-properties.x*max(error,0.0);
    } else if (pass==SPH_VELOCITY) {
        canonical[i].velocity=vec4(v+change+own*wall_gradient,0);
    } else {
        if (params.capillary.x>0.0) transport+=interface_samples[i].acceleration.xyz;
        if (pass==EOS_VELOCITY) transport-=change+own*wall_gradient;
        canonical[i].velocity=vec4(forced_velocity(p,v,dt)+dt*transport,0);
    }
}

// One optional secondary sheet sample per stable source ID. The primary PBF/SPH
// particles continue to carry all mass and rigid-body impulses.
struct EntrySample { vec4 position_age; vec4 velocity_level; };
layout(set=0,binding=17,std430) restrict buffer EntryWater { EntrySample entry[]; };

void advance_entry(uint i, vec3 p, vec3 fluid_v) {
    uint key=particle_ids[i];
    EntrySample s=entry[key];
    float dt=params.kernel.z, d=params.kernel.w;
    if (s.position_age.w>0.0) {
        vec3 v=s.velocity_level.xyz;
        v*=exp(-0.65*dt);
        v+=gravity()*dt;
        vec3 q=s.position_age.xyz+v*dt;
        float age=s.position_age.w+dt;
        bool returned=v.y<0.0 && q.y<=s.velocity_level.w;
        if (returned || age>1.5 || any(lessThan(q,vec3(0))) || any(greaterThan(q,params.extent_radius.xyz))) {
            entry[key].position_age.w=0.0;
            return;
        }
        for (uint id=0u; id<params.operation.y; ++id) {
            vec3 push=body_separation(id,q);
            q+=push;
            if (dot(push,push)>1e-10) {
                vec3 n=normalize(push);
                v-=min(0.0,dot(v,n))*n;
            }
        }
        entry[key]=EntrySample(vec4(q,age),vec4(v,s.velocity_level.w));
        return;
    }
    for (uint id=0u; id<params.operation.y; ++id) {
        if (has_compound(id)) continue;
        vec4 hydro=blocks[id].hydro;
        float h=blocks[id].rows[3].w;
        vec3 arm=p-cube_center(id);
        if (hydro.y<=0.0 || hydro.z>hydro.y+d || abs(p.y-hydro.y)>2.6*d ||
            any(greaterThan(abs(arm),vec3(1.74*h+3.5*d)))) continue;
        vec3 local=transpose(cube_basis(id))*arm;
        vec3 outside=max(abs(local)-h,vec3(0));
        if (length(outside)>3.5*d) continue;
        vec3 solid_v=blocks[id].rows[3].xyz+cross(blocks[id].angular_density.xyz,arm);
        float impact=-solid_v.y;
        vec2 outward=arm.xz/max(length(arm.xz),0.001);
        float emerging=fluid_v.y+dot(fluid_v.xz,outward);
        // Favor fast, outward-moving surface water on the loaded side.
        // A stable seed thins weak emissions without flicker between steps.
        uint hash=key*747796405u+2891336453u;
        hash=((hash>>((hash>>28u)+4u))^hash)*277803737u;
        float seed=float((hash>>22u)^hash)/4294967295.0;
        if (impact<1.3 || emerging<1.3+2.8*seed || length(arm.xz)<0.45*h) continue;
        // Advect a finer sample of displaced surface water. Closing speed supplies
        // the lift, while the measured flow and the tilt vary it along the rim.
        float speed=min(impact,10.0);
        vec2 lateral=outward*(0.14*speed)+0.36*fluid_v.xz+0.16*solid_v.xz;
        float loaded=clamp(dot(solid_v.xz,outward)/max(speed,1.0),-0.5,0.5);
        float launch=clamp((0.35+0.23*loaded)*speed+0.62*max(fluid_v.y,0.0)+0.10*emerging,0.8,5.7);
        entry[key]=EntrySample(vec4(p,dt),vec4(lateral.x,launch,lateral.y,hydro.y));
        return;
    }
}

// Explicit Coulomb projection inspired by Probst & Teschner (2024), Sec. 3.3.
// Estimate the normal impulse from the motion suppressed by the pane during the step.
vec3 project_glass_friction(uint i, vec3 start, vec3 end, float coefficient, float dt, inout float drain_time) {
    float radius=params.extent_radius.w;
    float tolerance=0.02*params.kernel.w;
    const float rest_speed=0.17;
    const float drain_recovery_time=0.75;
    bool in_bulk=correction[i].w>=0.60;
    // Fluid leaving a sheet or the main body needs time to separate into a droplet.
    if (in_bulk) drain_time=drain_recovery_time;
    vec2 gaps=min(end.xz,params.extent_radius.xz-end.xz);
    if (all(greaterThan(gaps,vec2(params.kernel.x)))) {
        if (!in_bulk) drain_time=max(0.0,drain_time-dt);
        return end;
    }
    vec3 travel=end-start;
    // Moving water or a sheet must separate from the pane before it can pin again.
    // A short interval outside its reach avoids re-pinning after a shallow rebound.
    if (length(travel)>rest_speed*dt) drain_time=drain_recovery_time;
    if (all(greaterThan(gaps,vec2(radius+tolerance)))) return end;

    vec3 free_velocity=canonical[i].velocity.xyz;
    if (params.operation.x==COMMIT) {
        free_velocity=forced_velocity(start,particles[i].velocity.xyz,dt);
        if (params.capillary.x>0.0) free_velocity+=dt*interface_samples[i].acceleration.xyz;
    }
    vec3 slide=travel;
    for (int axis=0; axis<=2; axis+=2) {
        float side=end[axis]>0.5*params.extent_radius[axis] ? 1.0 : -1.0;
        float gap=min(end[axis],params.extent_radius[axis]-end[axis]);
        if (gap>radius+tolerance || side*travel[axis]<-1e-5*params.kernel.w) continue;

        float normal_travel=max(0.0,side*(dt*free_velocity[axis]-travel[axis]));
        vec3 tangent=slide;
        tangent[axis]=0.0;
        float tangential_travel=length(tangent);
        float start_gap=min(start[axis],params.extent_radius[axis]-start[axis]);
        if (normal_travel>rest_speed*dt) drain_time=drain_recovery_time;
        bool can_pin=drain_time<=0.0 && start_gap<=radius+tolerance;
        // Use weaker sliding friction for moving water along the wetted pane.
        float friction=coefficient*(can_pin ? 1.0 : 0.20);
        float fraction=min(1.0,friction*normal_travel/max(tangential_travel,1e-8));
        slide-=fraction*tangent;
    }
    return end+(slide-travel);
}

void commit_particle(uint i, vec3 p) {
    float dt=params.kernel.z;
    vec3 start=particles[i].position.xyz;
    float coefficient=uintBitsToFloat(params.operation.w);
    float drain_time=0.0;
    if (coefficient>0.0) {
        drain_time=particles[i].velocity.w;
        vec3 candidate=project_glass_friction(i,start,p,coefficient,dt,drain_time);
        if (any(notEqual(candidate,p))) {
            bool clear=true;
            for (uint id=0; id<params.operation.y; ++id) {
                uint slot=id*params.grid_count.w+i;
                if (any(notEqual(contacts[slot].xyz,vec3(0))) || any(notEqual(body_separation(id,candidate),vec3(0)))) {
                    clear=false;
                    break;
                }
            }
            if (clear) p=candidate;
        }
    }
    vec3 v=(p-start)/dt;
    for (uint id=0; id<params.operation.y; ++id) {
        // A trapped particle can need a large geometric correction. Limit the kinetic kick.
        uint slot=id*params.grid_count.w+i;
        vec3 contact=contacts[slot].xyz/dt;
        float limit=1.5+length(blocks[id].rows[3].xyz)+length(particles[i].velocity.xyz);
        vec3 impulse=contact*min(1.0,limit/max(length(contact),1e-7));
        v+=impulse-contact;
        contacts[slot].xyz=impulse;
    }
    if (params.operation.y>0u) advance_entry(i,p,v);
    particles[i].velocity=vec4(v*params.dynamics.y,drain_time);
    particles[i].position=vec4(p,1);
}

// Blank, Nair & Pöschel (JFM 2024), sections 5 and 6. Liquid is incompressible
// here, so the quadrature volume m/rho is the rest lattice volume for every sample.
const uint RAW_NORMALS=13u, SMOOTH_NORMALS=14u, CAPILLARY_FORCE=15u;
vec2 wendland(float distance, float reach) {
    float q=distance/reach, t=1.0-q;
    float scale=3.342253805*pow(params.kernel.w/reach,3.0); // 21/(2*pi) * V/R^3
    return scale*t*t*t*vec2(t*(1.0+4.0*q),20.0/(reach*reach));
}

vec3 nearest_glass(vec3 p, out float gap) {
    gap=p.y; vec3 n=vec3(0,1,0);
    for(int a=0;a<3;a+=2) {
        float far=params.extent_radius[a]-p[a];
        if(min(p[a],far)<gap) {
            gap=min(p[a],far); n=vec3(0); n[a]=p[a]<far ? 1.0 : -1.0;
        }
    }
    return n;
}

void capillary_pass(uint i,uint pass) {
    vec3 p=predicted[i].xyz;
    float R=params.capillary.w, spacing=params.kernel.w;
    float theta=params.capillary.y, wall_gap;
    vec3 wall=nearest_glass(p,wall_gap);
    bool wet=theta<=1.570797;
    vec4 sample_i=pass==CAPILLARY_FORCE ? interface_samples[i].normal_delta : vec4(0);
    vec3 n=sample_i.xyz;
    if(pass==CAPILLARY_FORCE && dot(n,n)<0.5) {
        interface_samples[i].acceleration=vec4(0); return;
    }
    vec3 sum=vec3(0), liquid_gradient=vec3(0), exposed_gradient=vec3(0);
    float weights=0.0, active_weights=0.0;
    mat3 moment=mat3(0), difference=mat3(0);
    ivec3 lo=cell_of(p-R), hi=cell_of(p+R);
    for(int z=lo.z;z<=hi.z;z++) for(int y=lo.y;y<=hi.y;y++) for(int x=lo.x;x<=hi.x;x++) {
        uint j=head[cell_index(ivec3(x,y,z))];
        while(j!=EMPTY) {
            vec3 b=predicted[j].xyz-p;
            float r2=dot(b,b);
            if(r2<R*R) {
                vec2 w=wendland(sqrt(r2),R);
                vec3 grad=w.y*b;
                weights+=w.x;
                if(pass==RAW_NORMALS) sum-=grad;
                else if(pass==SMOOTH_NORMALS) {
                    sum+=w.x*interface_samples[j].raw.xyz;
                    if(!wet) exposed_gradient+=w.x*interface_samples[j].acceleration.xyz;
                }
                else {
                    moment+=outerProduct(b,grad);
                    vec3 nb=interface_samples[j].normal_delta.xyz;
                    if(dot(nb,nb)>0.5) {
                        difference+=outerProduct(nb-n,grad);
                        active_weights+=w.x;
                    }
                }
            }
            j=link[j];
        }
    }

    // Virtual solid samples are cell centred on the exterior of each actual pane.
    // Enumerate their union once, including at tank edges. The top is open.
    liquid_gradient=sum;
    if(wall_gap<R && (pass==RAW_NORMALS || (pass==CAPILLARY_FORCE && wet))) {
        ivec3 first=ivec3(ceil((p-R)/spacing-0.5)), last=ivec3(floor((p+R)/spacing-0.5));
        vec3 tangent=n-wall*dot(n,wall);
        vec3 ns=length(tangent)>1e-5 ? normalize(tangent)*sin(params.capillary.z)+wall*cos(params.capillary.z) : n;
        for(int z=first.z;z<=last.z;z++) for(int y=first.y;y<=last.y;y++) for(int x=first.x;x<=last.x;x++) {
            vec3 pos=(vec3(x,y,z)+0.5)*spacing;
            if(pos.y>=0.0 && all(greaterThanEqual(pos.xz,vec2(0))) &&
               all(lessThan(pos.xz,params.extent_radius.xz))) continue;
            vec3 b=pos-p;
            float r2=dot(b,b);
            if(r2>=R*R) continue;
            vec2 w=wendland(sqrt(r2),R);
            vec3 grad=w.y*b;
            if(pass==RAW_NORMALS) {sum-=grad; weights+=w.x;}
            else {
                moment+=outerProduct(b,grad);
                // Section 6.3 falls back to the ordinary curvature for an
                // under-supported thin film, without the solid normal extension.
                if(dot(-b,n)>=0.0 && (theta>0.5236 || interface_samples[i].raw.w>=0.6)) {
                    difference+=outerProduct(ns-n,grad);
                    active_weights+=w.x;
                }
            }
        }
    }
    if(pass==RAW_NORMALS) {
        interface_samples[i].raw=vec4(wet ? sum : liquid_gradient,weights);
        // Scratch until curvature is evaluated. This all-phase normal detects
        // exposure to air even when the liquid-only normal sees a flat substrate.
        interface_samples[i].acceleration=vec4(sum,0);
    } else if(pass==SMOOTH_NORMALS) {
        vec3 smooth_n=sum/max(weights,1e-6);
        float mag=length(smooth_n);
        n=vec3(0);
        bool exposed=wet || length(exposed_gradient)>weights*0.4/R;
        if(mag>0.4/R && exposed) {
            n=smooth_n/mag;
            float c=dot(n,wall);
            vec3 tangent=n-c*wall;
            // First virtual wall sample lies half a spacing behind the physical plane.
            float blend=clamp((wall_gap-0.5*spacing)/R,0.0,1.0);
            if(blend<1.0 && abs(c)<0.995) {
                // n points from liquid into air; wall points from solid into liquid.
                // Their scalar product on a spherical cap is cos(theta), measured through liquid.
                vec3 desired=normalize(tangent)*sin(theta)+wall*cos(theta);
                n=normalize(mix(desired,n,blend));
            }
        }
        interface_samples[i].normal_delta=vec4(n,length(interface_samples[i].raw.xyz));
    } else {
        vec3 force=vec3(0);
        if(determinant(moment)>1e-5 && active_weights>1e-4) {
            mat3 derivative=difference*inverse(moment);
            float curvature=-0.5*(derivative[0][0]+derivative[1][1]+derivative[2][2]);
            force=(1.0+1.0/active_weights)*params.capillary.x*curvature*n*sample_i.w;
        }
        interface_samples[i].acceleration=vec4(force,0);
    }
}

// Counting sort into spatial buckets. Each occupied cell reserves one contiguous range.
void sort_particles(uint i, uint pass) {
    uvec3 dims=(params.grid_count.xyz+1u)/2u;
    if (pass==ALLOCATE_CELLS) {
        if (i>=dims.x*dims.y*dims.z) return;
        uint size=cell_slots[i];
        if (size>0u) cell_slots[i]=atomicAdd(next_slot,size);
        return;
    }
    if (i>=params.grid_count.w) return;
    uvec3 cell=uvec3(cell_of(canonical[i].position.xyz))/2u;
    uint key=cell.x+dims.x*(cell.y+dims.y*cell.z);
    if (pass==COUNT_CELLS) {
        atomicAdd(cell_slots[key],1u);
    } else {
        uint slot=atomicAdd(cell_slots[key],1u);
        particles[slot]=canonical[i];
        particle_ids[slot]=i;
    }
}

void main() {
    uint i = gl_GlobalInvocationID.x;
    uint pass = params.operation.x;
    if (pass>=COUNT_CELLS && pass<=GATHER_PARTICLES) { sort_particles(i,pass); return; }
    uint body_count = params.operation.y;
    if (pass == PICK_CUBE) {
        if (i==0u) {
            local_hit_depth = vec4(0);
            for (uint id=0; id<body_count; ++id) test_pick(id);
        }
        return;
    }
    if (pass == SAMPLE_BLOCK_WATER) { sample_block_water(gl_WorkGroupID.y,gl_WorkGroupID.x,gl_LocalInvocationID.x); return; }
    if (pass == SUM_BLOCK_CONTACTS) { sum_block_contacts(gl_WorkGroupID.y,gl_WorkGroupID.x,gl_LocalInvocationID.x); return; }
    if (pass == MOVE_CUBE) { move_cube(gl_WorkGroupID.x,gl_LocalInvocationID.x); return; }
    if (pass == REACT_CUBE) { react_cube(gl_WorkGroupID.x,gl_LocalInvocationID.x); return; }
    if (pass == COLLIDE_BLOCKS) { if (i==0u) collide_blocks(); return; }
    if (pass == DRAW_BLOCKS) {
        if (i<body_count) {
            uint slot = uint(blocks[i].contact_properties.w);
            if (has_compound(i)) {
                uint base = 3u*slot;
                int shape = int(blocks[i].collision_mass.w);
                for (uint r=0; r<3; ++r) {
                    vec4 row=blocks[i].rows[r];
                    switch (shape) {
                        case SWIM_RING: ring_rows[base+r]=row; break;
                        case PUFFERFISH: puffer_rows[base+r]=row; break;
                        case STARFISH: starfish_rows[base+r]=row; break;
                        case CORAL: coral_rows[base+r]=row; break;
                        case SAILBOAT: sailboat_rows[base+r]=row; break;
                        default: duck_rows[base+r]=row; break;
                    }
                }
            } else {
                uint base = 4u*slot;
                for (uint r=0; r<3; ++r) render_rows[base+r] = blocks[i].rows[r];
                render_rows[base+3] = vec4(blocks[i].rows[3].xyz,blocks[i].contact_properties.z);
            }
        }
        return;
    }
    if (pass == CLEAR_GRID) {
        if (i < params.grid_count.x * params.grid_count.y * params.grid_count.z) head[i] = EMPTY;
        return;
    }
    if (i >= params.grid_count.w) return;
    float dt = params.kernel.z;
    if (pass==EOS_PRESSURE) {
        // Linear weakly compressible equation of state, with zero tension at the free surface.
        float density=max(1.0,correction[i].w);
        lambda[i]=params.block_drag.w*(density-1.0)/(density*density);
        return;
    }
    if (pass==COPY_VELOCITY) {
        particles[i].velocity.xyz=canonical[i].velocity.xyz;
        return;
    }
    if (pass==ADVECT) {
        vec3 p=in_tank(particles[i].position.xyz+dt*canonical[i].velocity.xyz);
        for (uint id=0; id<body_count; ++id) {
            vec3 push=body_separation(id,p);
            contacts[id*params.grid_count.w+i]=vec4(push,0);
            p+=push;
        }
        commit_particle(i,p);
        return;
    }
    if (pass>=SPH_PROPERTIES) {
        sph_pass(i,pass);
        return;
    }
    if (pass == SEED_PREDICTION) {
        predicted[i] = particles[i].position;
    } else if (pass == PREDICT) {
        vec3 p = particles[i].position.xyz;
        vec3 v = forced_velocity(p, particles[i].velocity.xyz, dt);
        p = in_tank(p + dt*v);
        for (uint id=0; id<body_count; ++id) {
            vec3 push = body_separation(id,p);
            contacts[id*params.grid_count.w+i] = vec4(push,0);
            p += push;
        }
        predicted[i] = vec4(p,1);
    } else if (pass == BUILD_GRID) {
        link[i] = atomicExchange(head[cell_index(cell_of(predicted[i].xyz))], i);
    } else if (pass >= 13u && pass <= 15u) {
        capillary_pass(i,pass);
    } else if (pass == DENSITY || pass == DELTA || pass == COHESIVE_DELTA) {
        solve(i, pass == DENSITY);
    } else if (pass == APPLY) {
        vec3 p = in_tank(predicted[i].xyz + correction[i].xyz);
        for (uint id=0; id<body_count; ++id) {
            vec3 push = body_separation(id,p);
            contacts[id*params.grid_count.w+i].xyz += push;
            p += push;
        }
        predicted[i].xyz = p;
    } else if (pass == COMMIT) {
        commit_particle(i,predicted[i].xyz);
    } else if (pass == DRAW) {
        uint id=particle_ids[i];
        canonical[id]=particles[i];
        vec3 p = particles[i].position.xyz;
        // Three transform rows followed by INSTANCE_CUSTOM for the particle shader.
        vec3 v = particles[i].velocity.xyz;
        rows[4u*id] = vec4(1,0,0,p.x);
        rows[4u*id+1u] = vec4(0,1,0,p.y);
        rows[4u*id+2u] = vec4(0,0,1,p.z);
        rows[4u*id+3u] = vec4(length(v), dot(v,-gravity_direction.xyz), correction[i].w, 0);
    }
}
