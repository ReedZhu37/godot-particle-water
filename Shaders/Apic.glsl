#[compute]
#version 450
layout(local_size_x=64) in;

struct Particle { vec4 position; vec4 velocity; };
struct FaceGrid {
    ivec4 weight;     // xyz mass on staggered faces, w occupied cell flag
    ivec4 momentum;
    vec4 velocity;
    vec4 extended;
    vec4 pressure;    // x pressure impulse, z integrated divergence
};
struct AffineVelocity { vec4 row[3]; };
layout(set=0,binding=0,std430) readonly restrict buffer State { Particle particles[]; };
layout(set=0,binding=1,std430) readonly restrict buffer Ids { uint ids[]; };
layout(set=0,binding=2,std430) restrict buffer Grid { FaceGrid grid[]; };
layout(set=0,binding=3,std430) restrict buffer Affine { AffineVelocity affine[]; };
layout(set=0,binding=4,std430) writeonly restrict buffer Output { Particle scratch[]; };
layout(push_constant,std430) uniform Parameters {
    uvec4 size_count;
    uint pass, source;
    float spacing;
    uint padding;
} params;

const uint CLEAR=0u, SCATTER=1u, NORMALIZE=2u, DIVERGENCE=3u, PRESSURE=4u,
           PROJECT=5u, EXTEND=6u, GATHER=7u;
const float EMPTY_FACE=1e20;
// Core GLSL storage-buffer atomics support integer addition.
const float FIXED_SCALE=4096.0;

ivec3 extent() { return ivec3(params.size_count.xyz); }
uvec3 nodes() { return params.size_count.xyz+1u; }

uint index_of(ivec3 c) {
    uvec3 n=nodes();
    return uint(c.x)+n.x*(uint(c.y)+n.y*uint(c.z));
}

ivec3 node_of(uint i) {
    uvec3 n=nodes();
    return ivec3(i%n.x,(i/n.x)%n.y,i/(n.x*n.y));
}

bool inside(ivec3 c) {
    return all(greaterThanEqual(c,ivec3(0))) && all(lessThan(c,extent()));
}

bool liquid(ivec3 c) {
    return inside(c) && grid[index_of(c)].weight.w!=0;
}

ivec3 face_limit(int axis) {
    ivec3 hi=extent()-1;
    hi[axis]++;
    return hi;
}

bool face_exists(ivec3 c,int axis) {
    return all(greaterThanEqual(c,ivec3(0))) && all(lessThanEqual(c,face_limit(axis)));
}

bool solid_face(ivec3 c,int axis) {
    return c[axis]==0 || c[axis]==extent()[axis];
}

struct Stencil { ivec3 base; vec3 fraction; };

Stencil stencil(vec3 p,int axis) {
    vec3 offset=vec3(0.5);
    offset[axis]=0.0;
    vec3 q=p/params.spacing-offset;
    ivec3 base=ivec3(floor(q));
    return Stencil(base,q-vec3(base));
}

float linear_weight(vec3 fraction,ivec3 corner) {
    vec3 weights=mix(1.0-fraction,fraction,vec3(corner));
    return weights.x*weights.y*weights.z;
}

void scatter(uint i) {
    vec3 p=particles[i].position.xyz;
    ivec3 cell=clamp(ivec3(floor(p/params.spacing)),ivec3(0),extent()-1);
    atomicOr(grid[index_of(cell)].weight.w,1);
    for (int axis=0; axis<3; ++axis) {
        Stencil s=stencil(p,axis);
        vec3 row=affine[ids[i]].row[axis].xyz;
        float velocity=particles[i].velocity[axis];
        for (int z=0; z<2; ++z)
        for (int y=0; y<2; ++y)
        for (int x=0; x<2; ++x) {
            ivec3 corner=ivec3(x,y,z);
            ivec3 face=s.base+corner;
            if (!face_exists(face,axis) || solid_face(face,axis)) continue;
            int mass=int(round(linear_weight(s.fraction,corner)*FIXED_SCALE));
            if (mass==0) continue;
            vec3 offset=(vec3(corner)-s.fraction)*params.spacing;
            uint at=index_of(face);
            atomicAdd(grid[at].weight[axis],mass);
            atomicAdd(grid[at].momentum[axis],int(round(float(mass)*(velocity+dot(row,offset)))));
        }
    }
}

void normalize_faces(uint i,ivec3 c) {
    for (int axis=0; axis<3; ++axis) {
        int mass=grid[i].weight[axis];
        grid[i].velocity[axis]=solid_face(c,axis) || mass==0
            ? 0.0 : float(grid[i].momentum[axis])/float(mass);
    }
}

void divergence(uint i,ivec3 c) {
    if (!liquid(c)) return;
    float flux=0.0;
    for (int axis=0; axis<3; ++axis) {
        ivec3 next=c;
        next[axis]++;
        flux+=grid[index_of(next)].velocity[axis]-grid[i].velocity[axis];
    }
    grid[i].pressure.z=flux*params.spacing;
}

void solve_pressure(uint i,ivec3 c) {
    // Red-black SOR updates disjoint cells in each dispatch.
    if (!liquid(c) || uint((c.x+c.y+c.z)&1)!=params.source) return;
    float sum=0.0, diagonal=0.0;
    for (int axis=0; axis<3; ++axis)
    for (int sign=-1; sign<=1; sign+=2) {
        ivec3 next=c;
        next[axis]+=sign;
        // Solid walls give zero normal flux. Air supplies a zero pressure value.
        if (!inside(next)) continue;
        diagonal+=1.0;
        if (liquid(next)) sum+=grid[index_of(next)].pressure.x;
    }
    float relaxed=(sum-grid[i].pressure.z)/max(1.0,diagonal);
    grid[i].pressure.x=mix(grid[i].pressure.x,relaxed,1.55);
}

void project(uint i,ivec3 c) {
    for (int axis=0; axis<3; ++axis) {
        float v=EMPTY_FACE;
        if (face_exists(c,axis)) {
            ivec3 before=c;
            before[axis]--;
            bool left=liquid(before), right=liquid(c);
            if (solid_face(c,axis)) v=0.0;
            else if (left || right) {
                float p0=left ? grid[index_of(before)].pressure.x : 0.0;
                float p1=right ? grid[i].pressure.x : 0.0;
                v=grid[i].velocity[axis]-(p1-p0)/params.spacing;
            }
        }
        grid[i].extended[axis]=v;
    }
}

float face_velocity(uint at,int axis) {
    return params.source==0u ? grid[at].velocity[axis] : grid[at].extended[axis];
}

void extend_velocity(uint i,ivec3 c) {
    for (int axis=0; axis<3; ++axis) {
        float v=face_velocity(i,axis);
        if (v==EMPTY_FACE && face_exists(c,axis)) {
            float sum=0.0;
            int count=0;
            for (int d=0; d<3; ++d)
            for (int sign=-1; sign<=1; sign+=2) {
                ivec3 next=c;
                next[d]+=sign;
                if (!face_exists(next,axis)) continue;
                float neighbor=face_velocity(index_of(next),axis);
                if (neighbor==EMPTY_FACE) continue;
                sum+=neighbor;
                count++;
            }
            if (count>0) v=sum/float(count);
        }
        if (params.source==0u) grid[i].extended[axis]=v;
        else grid[i].velocity[axis]=v;
    }
}

void gather(uint i) {
    vec3 velocity=particles[i].velocity.xyz;
    for (int axis=0; axis<3; ++axis) {
        Stencil s=stencil(particles[i].position.xyz,axis);
        float total=0.0, weighted_speed=0.0;
        vec3 moment=vec3(0.0), center=vec3(0.0);
        for (int z=0; z<2; ++z)
        for (int y=0; y<2; ++y)
        for (int x=0; x<2; ++x) {
            ivec3 corner=ivec3(x,y,z);
            ivec3 face=s.base+corner;
            // Outside the tank, extend tangential velocity and keep normal velocity zero.
            ivec3 clamped=clamp(face,ivec3(0),face_limit(axis));
            float v=face_velocity(index_of(clamped),axis);
            if (v==EMPTY_FACE) continue;
            float w=linear_weight(s.fraction,corner);
            vec3 offset=vec3(corner)-s.fraction;
            total+=w;
            weighted_speed+=w*v;
            moment+=w*v*offset;
            center+=w*offset;
        }
        vec3 row=vec3(0.0);
        if (total>1e-5) {
            velocity[axis]=weighted_speed/total;
            // The linear stencil covariance varies with the subcell coordinate.
            // Keep the affine fit bounded when the particle lies on a sampling plane.
            vec3 variance=max(s.fraction*(1.0-s.fraction),vec3(0.0001));
            row=(moment-velocity[axis]*center)/(params.spacing*total*variance);
        }
        affine[ids[i]].row[axis]=vec4(row,0);
    }
    scratch[i].velocity=vec4(velocity,0);
}

void main() {
    uint i=gl_GlobalInvocationID.x;
    if (params.pass==SCATTER || params.pass==GATHER) {
        if (i>=params.size_count.w) return;
        if (params.pass==SCATTER) scatter(i);
        else gather(i);
        return;
    }
    uvec3 n=nodes();
    if (i>=n.x*n.y*n.z) return;
    ivec3 c=node_of(i);
    switch (params.pass) {
        case CLEAR: {
            // Keep the previous pressure in previously occupied cells as a warm start.
            float warm=grid[i].weight.w!=0 ? grid[i].pressure.x : 0.0;
            grid[i]=FaceGrid(ivec4(0),ivec4(0),vec4(0),vec4(0),vec4(warm,0,0,0));
            break;
        }
        case NORMALIZE: normalize_faces(i,c); break;
        case DIVERGENCE: divergence(i,c); break;
        case PRESSURE: solve_pressure(i,c); break;
        case PROJECT: project(i,c); break;
        case EXTEND: extend_velocity(i,c); break;
    }
}
