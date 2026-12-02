#[compute]
#version 450
layout(local_size_x = 64) in;

struct Particle { vec4 position; vec4 velocity; };
layout(set = 0, binding = 0, std430) restrict buffer State {
    vec4 angular_density;     // World angular velocity, body density relative to water.
    vec4 hydro;               // Immersed fraction, sampled surface height, floor clearance.
    vec4 contact_properties;  // Body/tank friction and normal restitution.
    Particle particles[];
};
layout(set = 0, binding = 1, std430) restrict buffer Prediction { vec4 predicted[]; };
layout(set = 0, binding = 2, std430) restrict buffer Multipliers { float lambda[]; };
layout(set = 0, binding = 3, std430) restrict buffer Displacements { vec4 correction[]; };
layout(set = 0, binding = 4, std430) restrict buffer Heads { uint head[]; };
layout(set = 0, binding = 5, std430) restrict buffer Links { uint link[]; };
layout(set = 0, binding = 6, std430) writeonly restrict buffer Instances { vec4 rows[]; };
// Three transform rows and one custom-data row. The same buffer draws the cube.
layout(set = 0, binding = 7, std430) restrict buffer CubeInstance { vec4 cube_rows[4]; };
layout(push_constant, std430) uniform Parameters {
    uvec4 grid_count;    // grid dimensions and number of particles
    vec4 extent_radius;  // tank dimensions and particle collision radius
    vec4 kernel;         // support radius, inverse rest density, dt, lattice spacing
    uvec4 operation;
    vec4 flow;           // XSPH blend, cohesion acceleration, glass adhesion, glass drag
    vec4 dynamics;       // gravity, per-step velocity retention, artificial pressure, relaxation
    vec4 block_drag;     // linear, quadratic and angular water resistance
} params;

// Equal-mass pair forces in scene units. Applied once per time step before constraint relaxation.
const uint COHESIVE_DELTA = 10u;
const uint SEED_PREDICTION = 11u;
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

vec3 glass_velocity(vec3 p, vec3 v, float dt) {
    // Fixed planar glass. The upper Y bound is a solver limit, not a pane.
    vec3 lo=1.0-smoothstep(vec3(params.extent_radius.w),vec3(params.kernel.x),p);
    vec3 hi=1.0-smoothstep(vec3(params.extent_radius.w),vec3(params.kernel.x),params.extent_radius.xyz-p);
    hi.y=0.0;
    vec3 wall=lo+hi;
    vec3 tangential=vec3(wall.y+wall.z,wall.x+wall.z,wall.x+wall.y);
    return v*exp(-params.flow.w*dt*tangential) + params.flow.z*dt*(hi-lo);
}

vec3 cube_center() { return vec3(cube_rows[0].w,cube_rows[1].w,cube_rows[2].w); }
mat3 cube_basis() { return transpose(mat3(cube_rows[0].xyz,cube_rows[1].xyz,cube_rows[2].xyz)); }
vec3 box_extent(mat3 basis,float h) { return (abs(basis[0])+abs(basis[1])+abs(basis[2]))*h; }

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
const uint LAYERS=26u;
const float layer_height=0.16;
shared uint bins[4u*LAYERS];
shared vec4 water_motion[64], forces[64], moments[64];
shared float surface[4];

vec2 probe_xz(uint probe,vec3 c,vec3 extent) {
    vec2 side=vec2((probe&1u)==0u?-1.0:1.0,(probe&2u)==0u?-1.0:1.0);
    vec2 reach=extent.xz+0.17;
    return clamp(c.xz+side*reach,vec2(0.25),params.extent_radius.xz-0.25);
}

void sample_water(uint lane,vec3 c,vec3 extent) {
    for (uint k=lane;k<4u*LAYERS;k+=64u) bins[k]=0u;
    barrier();
    vec2 probes[4];
    for (uint s=0u;s<4u;++s) probes[s]=probe_xz(s,c,extent);
    vec4 local_flow=vec4(0);
    for (uint i=lane;i<params.grid_count.w;i+=64u) {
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
    water_motion[lane]=local_flow;
    barrier();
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
    for (uint stride=32u;stride>0u;stride>>=1u) {
        if (lane<stride) water_motion[lane]+=water_motion[lane+stride];
        barrier();
    }
}

void wall_impulse(vec3 r,vec3 n,float inv_inertia,inout vec3 v,inout vec3 omega) {
    vec3 relative=v+cross(omega,r);
    float inward=dot(relative,n);
    if (inward>=0.0) return;
    vec3 lever=cross(r,n);
    float bounce=inward < -0.8 ? contact_properties.y : 0.0;
    float j=-(1.0+bounce)*inward/(1.0+inv_inertia*dot(lever,lever));
    v+=j*n; omega+=inv_inertia*j*lever;
    relative=v+cross(omega,r);
    vec3 tangential=relative-dot(relative,n)*n;
    float speed=length(tangential);
    if (speed<1e-6) return;
    vec3 t=tangential/speed, arm=cross(r,t);
    float friction=min(contact_properties.x*j,speed/(1.0+inv_inertia*dot(arm,arm)));
    v-=friction*t; omega-=inv_inertia*friction*arm;
}

void collide_tank(mat3 basis,float h,inout vec3 c,inout vec3 v,inout vec3 omega) {
    vec3 extent=box_extent(basis,h), tank=params.extent_radius.xyz;
    c=max(c,extent); c.xz=min(c.xz,tank.xz-extent.xz);
    // Solve normal and friction impulses at touching corners, with an open top.
    for (int sweep=0;sweep<3;++sweep) for (int i=0;i<8;++i) {
        vec3 signs=vec3((i&1)==0?-1:1,(i&2)==0?-1:1,(i&4)==0?-1:1);
        vec3 r=basis*(h*signs), q=c+r;
        float inv_inertia=1.5/(h*h);
        if(q.y<0.002) wall_impulse(r,vec3(0,1,0),inv_inertia,v,omega);
        if(q.x<0.002) wall_impulse(r,vec3(1,0,0),inv_inertia,v,omega);
        if(q.x>tank.x-0.002) wall_impulse(r,vec3(-1,0,0),inv_inertia,v,omega);
        if(q.z<0.002) wall_impulse(r,vec3(0,0,1),inv_inertia,v,omega);
        if(q.z>tank.z-0.002) wall_impulse(r,vec3(0,0,-1),inv_inertia,v,omega);
    }
}

void move_cube(uint lane) {
    float dt=params.kernel.z,h=cube_rows[3].w, density=angular_density.w;
    vec3 c=cube_center(), v=cube_rows[3].xyz, omega=angular_density.xyz;
    mat3 basis=cube_basis();
    vec3 extent=box_extent(basis,h);
    sample_water(lane,c,extent);
    // 4x4x4 equal-volume samples integrate displaced volume and its moment about the centre of mass.
    vec3 sample_index=vec3(lane%4u,(lane/4u)%4u,lane/16u);
    vec3 arm=basis*((sample_index-1.5)*(0.5*h));
    vec3 point=c+arm;
    vec2 lo=probe_xz(0u,c,extent), hi=probe_xz(3u,c,extent);
    vec2 uv=clamp((point.xz-lo)/max(hi-lo,vec2(1e-4)),vec2(0),vec2(1));
    float level=mix(mix(surface[0],surface[1],uv.x),mix(surface[2],surface[3],uv.x),uv.y);
    float wet=level>0.0 ? clamp(0.5+(level-point.y)/(0.5*extent.y),0.0,1.0) : 0.0;
    vec3 flow=water_motion[0].xyz/max(water_motion[0].w,1.0);
    vec3 slip=flow-v-cross(omega,arm);
    vec3 acceleration=wet/density*(vec3(0,params.dynamics.x,0)+(params.block_drag.x+params.block_drag.y*length(slip))*slip);
    forces[lane]=vec4(acceleration,wet);
    moments[lane]=vec4(cross(arm,acceleration),level);
    barrier();
    for (uint stride=32u;stride>0u;stride>>=1u) {
        if (lane<stride) { forces[lane]+=forces[lane+stride]; moments[lane]+=moments[lane+stride]; }
        barrier();
    }
    if (lane==0u) {
        float fraction=forces[0].w/64.0;
        v+=dt*(vec3(0,-params.dynamics.x,0)+forces[0].xyz/64.0);
        omega+=dt*(1.5/(h*h))*moments[0].xyz/64.0;
        omega*=exp(-dt*(0.04+params.block_drag.z*fraction));
        basis=advance_basis(basis,omega,dt);
        c+=dt*v;
        collide_tank(basis,h,c,v,omega);
        mat3 row=transpose(basis);
        cube_rows[0]=vec4(row[0],c.x); cube_rows[1]=vec4(row[1],c.y); cube_rows[2]=vec4(row[2],c.z);
        cube_rows[3].xyz=v; angular_density.xyz=omega;
        hydro=vec4(fraction,moments[0].w/64.0,c.y-box_extent(basis,h).y,0);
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

vec3 cube_separation(vec3 p) {
    float h=cube_rows[3].w,radius=params.extent_radius.w;
    if (h==0.0) return vec3(0);
    vec3 c=cube_center();
    if (any(greaterThan(abs(p-c),vec3(1.733*h+radius)))) return vec3(0);
    mat3 basis=cube_basis();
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

void react_cube(uint lane) {
    uint count=params.grid_count.w;
    vec3 c=cube_center(),v=cube_rows[3].xyz,omega=angular_density.xyz;
    vec4 sum=vec4(0); vec3 torque=vec3(0);
    for(uint j=lane;j<count;j+=64u) {
        vec3 impulse=correction[count+j].xyz;
        float magnitude=length(impulse);
        if(magnitude<1e-5) continue;
        vec3 n=impulse/magnitude, arm=particles[j].position.xyz-c;
        // Hydrostatics already supports resting contact. Transfer the closing-speed part of impact.
        float closing=dot(v+cross(omega,arm)-(particles[j].velocity.xyz-impulse),n);
        vec3 impact=min(magnitude,max(0.0,closing-0.20))*n;
        sum.xyz+=impact; sum.w+=min(1.0,length(impact));
        torque+=cross(arm,impact);
    }
    forces[lane]=sum; moments[lane]=vec4(torque,0);
    barrier();
    for(uint stride=32u;stride>0u;stride>>=1u) {
        if(lane<stride){forces[lane]+=forces[lane+stride];moments[lane]+=moments[lane+stride];}
        barrier();
    }
    if(lane==0u) {
        float h=cube_rows[3].w, edge=2.0*h/params.kernel.w;
        float effective_mass=angular_density.w*edge*edge*edge+forces[0].w;
        cube_rows[3].xyz-=forces[0].xyz/effective_mass;
        angular_density.xyz-=(1.5/(h*h))*moments[0].xyz/effective_mass;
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
                        transport -= dt*dt*params.flow.y*strength*d*inversesqrt(max(r2,1e-12));
                        transport += dt*params.flow.x*w*inv_rest*(particles[j].velocity.xyz-particles[i].velocity.xyz);
                    }
                }
            }
            j = link[j];
        }
    }
    float wall_fraction = 0.0;
    vec3 wall_gradient = vec3(0.0), far_wall = params.extent_radius.xyz - p;
    wall_support(p.x, vec3(1,0,0), wall_fraction, wall_gradient);
    wall_support(p.y, vec3(0,1,0), wall_fraction, wall_gradient);
    wall_support(p.z, vec3(0,0,1), wall_fraction, wall_gradient);
    wall_support(far_wall.x, vec3(-1,0,0), wall_fraction, wall_gradient);
    wall_support(far_wall.y, vec3(0,-1,0), wall_fraction, wall_gradient);
    wall_support(far_wall.z, vec3(0,0,-1), wall_fraction, wall_gradient);
    if (density_pass) {
        gradient_sum += wall_gradient;
        float relative_density = density * inv_rest + wall_fraction;
        correction[i].w = relative_density;
        float compression = max(relative_density - 1.0, 0.0);
        lambda[i] = -compression / (gradient_sum_sq + dot(gradient_sum,gradient_sum) + params.dynamics.w/(h*h));
    } else {
        shift += own_lambda * wall_gradient + transport;
        float limit = 0.3 * params.kernel.w;
        correction[i].xyz = shift * min(1.0, limit / max(length(shift), 1e-8));
    }
}

void main() {
    uint i = gl_GlobalInvocationID.x;
    uint pass = params.operation.x;
    if (pass == MOVE_CUBE) { move_cube(gl_LocalInvocationID.x); return; }
    if (pass == REACT_CUBE) { react_cube(gl_LocalInvocationID.x); return; }
    if (pass == CLEAR_GRID) {
        if (i < params.grid_count.x * params.grid_count.y * params.grid_count.z) head[i] = EMPTY;
        return;
    }
    if (i >= params.grid_count.w) return;
    float dt = params.kernel.z;
    if (pass == SEED_PREDICTION) {
        predicted[i] = particles[i].position;
    } else if (pass == PREDICT) {
        vec3 p = particles[i].position.xyz;
        vec3 v = glass_velocity(p, particles[i].velocity.xyz + vec3(0,-params.dynamics.x,0)*dt, dt);
        p = in_tank(p + dt*v);
        vec3 push = cube_separation(p);
        correction[params.grid_count.w+i] = vec4(push,0);
        predicted[i] = vec4(p+push,1);
    } else if (pass == BUILD_GRID) {
        link[i] = atomicExchange(head[cell_index(cell_of(predicted[i].xyz))], i);
    } else if (pass == DENSITY || pass == DELTA || pass == COHESIVE_DELTA) {
        solve(i, pass == DENSITY);
    } else if (pass == APPLY) {
        vec3 p = in_tank(predicted[i].xyz + correction[i].xyz);
        vec3 push = cube_separation(p);
        predicted[i].xyz = p + push;
        correction[params.grid_count.w+i].xyz += push;
    } else if (pass == COMMIT) {
        vec3 v = (predicted[i].xyz - particles[i].position.xyz) / dt;
        if (cube_rows[3].w > 0.0) {
            // A trapped particle can need a large geometric correction. Limit the kinetic kick.
            vec3 contact = correction[params.grid_count.w+i].xyz / dt;
            float limit = 1.5 + length(cube_rows[3].xyz) + length(particles[i].velocity.xyz);
            vec3 impulse = contact * min(1.0, limit/max(length(contact),1e-7));
            v += impulse-contact;
            correction[params.grid_count.w+i].xyz = impulse;
        }
        particles[i].velocity = vec4(v * params.dynamics.y, 0);
        particles[i].position = predicted[i];
    } else if (pass == DRAW) {
        vec3 p = particles[i].position.xyz;
        // Three transform rows followed by INSTANCE_CUSTOM for the particle shader.
        vec3 v = particles[i].velocity.xyz;
        rows[4u*i] = vec4(1,0,0,p.x);
        rows[4u*i+1u] = vec4(0,1,0,p.y);
        rows[4u*i+2u] = vec4(0,0,1,p.z);
        rows[4u*i+3u] = vec4(length(v), v.y, correction[i].w, 0);
    }
}
