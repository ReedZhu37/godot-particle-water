#[compute]
#version 450
layout(local_size_x=64) in;
struct Particle { vec4 position; vec4 velocity; };
layout(set=0,binding=0,std430) readonly restrict buffer State { Particle particles[]; };
layout(set=0,binding=1,std430) restrict buffer Neighbors { uint grid[]; }; // cell heads then one link per particle
struct Kernel { vec4 center_weight; vec4 extent; vec4 row0; vec4 row1; vec4 row2; };
layout(set=0,binding=2,std430) restrict buffer Shapes { Kernel shapes[]; };
layout(set=0,binding=3,std430) restrict buffer Sum { uint density[]; };
layout(set=0,binding=4,r32f) uniform writeonly restrict image3D field;
layout(set=0,binding=5,std430) readonly restrict buffer ParticleIds { uint particle_ids[]; };
struct EntrySample { vec4 position_age; vec4 velocity_level; };
layout(set=0,binding=6,std430) readonly restrict buffer EntryWater { EntrySample entry[]; };
layout(set=0,binding=7,std430) restrict buffer EntryNeighbors { uint splash_grid[]; };
layout(push_constant,std430) uniform Params {
    ivec4 grid_count;   // neighbor grid dimensions and particle count
    ivec4 volume_pass;  // density lattice dimensions and operation
    vec4 tank;          // tank dimensions and rest spacing
    vec4 fit;           // fit reach in spacings, rim stretch, rim smoothing, sparse sheet coverage
    vec4 support;       // isolated and connected support radii (in spacings), spray scale, entry sheet strength
    vec4 detail;        // strength of moving crest and spray detail
} pc;
const float fixed_point=65536.0;
int flatten(ivec3 p,ivec3 dims) { return p.x+dims.x*(p.y+dims.y*p.z); }
ivec3 cell(vec3 p) { return clamp(ivec3(floor(p/(pc.tank.w*pc.fit.x))),ivec3(0),pc.grid_count.xyz-1); }
int link_offset() { return pc.grid_count.x*pc.grid_count.y*pc.grid_count.z; }
float moving_detail(vec3 p,vec3 velocity) {
    vec3 gap=min(p,pc.tank.xyz-p);
    return pc.detail.x*smoothstep(0.6,5.0,dot(velocity,velocity))
           *smoothstep(0.9,2.5,min(gap.x,min(gap.y,gap.z))/pc.tank.w);
}
float variation_for(uint id) {
    uint seed=id*747796405u+2891336453u;
    uint bits=((seed>>((seed>>28u)+4u))^seed)*277803737u;
    return float((bits>>22u)^bits)/4294967295.0;
}
void insert_particle(uint i) {
    grid[link_offset()+i]=atomicExchange(grid[flatten(cell(particles[i].position.xyz),pc.grid_count.xyz)],i+1u);
}

void fit_kernel(uint i) {
    vec3 p=particles[i].position.xyz;
    ivec3 c=cell(p);
    float d=pc.tank.w, weight=1.0, near_weight=0.0, strongest=0.0;
    const float spray_reach=2.65; // Within even the minimum neighborhood search radius.
    float nearest2=spray_reach*spray_reach;
    vec3 mean=vec3(0);
    mat3 moment=mat3(0.0);
    for(int z=max(c.z-1,0);z<=min(c.z+1,pc.grid_count.z-1);z++)
    for(int y=max(c.y-1,0);y<=min(c.y+1,pc.grid_count.y-1);y++)
    for(int x=max(c.x-1,0);x<=min(c.x+1,pc.grid_count.x-1);x++) {
        uint next=grid[flatten(ivec3(x,y,z),pc.grid_count.xyz)];
        while(next!=0u) {
            uint j=next-1u;
            vec3 v=(particles[j].position.xyz-p)/d;
            float r2=dot(v,v), q2=r2/(pc.fit.x*pc.fit.x);
            if(i!=j && q2<1.0) {
                nearest2=min(nearest2,r2);
                float near=max(0.0,1.0-r2/(spray_reach*spray_reach));
                near_weight+=near*near;
                // Downweight distant samples moving away from this water sheet.
                vec3 dv=particles[j].velocity.xyz-particles[i].velocity.xyz;
                float w=mix(near*near,(1.0-q2)*(1.0-q2),1.0/(1.0+dot(dv,dv)));
                mean+=w*v; moment+=w*outerProduct(v,v); weight+=w;
                strongest=max(strongest,w);
            }
            next=grid[link_offset()+j];
        }
    }
    mean/=weight;
    // Regularized covariance yields an ellipsoid directly without a per-particle eigensolve.
    // Dividing by the cube root of its determinant keeps the kernel volume independent of shape.
    float connected=smoothstep(0.06,3.0,near_weight);
    // Require support from multiple neighbors before fitting a sheet or filament.
    float rim=smoothstep(0.08,0.85,weight-1.0-strongest);
    mat3 covariance=moment/weight-outerProduct(mean,mean)+mat3(0.16);
    float stretch=pc.fit.y*rim;
    mat3 shape=(1.0-stretch)*covariance+stretch*covariance*covariance;
    shape*=pow(max(determinant(shape),1e-8),-1.0/3.0);
    float support=d*mix(pc.support.x,pc.support.y,connected);
    float orient=max(connected,rim);
    mat3 squared=(mat3(1.0)*(1.0-orient)+shape*orient)*support*support;
    vec3 center=p+d*mix(0.46*connected,pc.fit.z,rim)*mean;
    // Fade the normal component of the center shift smoothly next to each wall.
    center=mix(p,center,smoothstep(vec3(0.65*d),vec3(1.5*d),min(p,pc.tank.xyz-p)));
    float amplitude=1.5666815*d*d*d*inversesqrt(determinant(squared)); // normalized 3D Poly6
    vec3 velocity=particles[i].velocity.xyz;
    float motion=moving_detail(p,velocity);
    // In a thin patch the cofactor matrix is dominated by the sheet normal.
    // Extend the optical footprint in the other two directions at its original peak.
    if(pc.fit.w>0.0 && rim>0.0 && near_weight<5.0) {
        mat3 scatter=moment/weight-outerProduct(mean,mean);
        mat3 cof=mat3(cross(scatter[1],scatter[2]),cross(scatter[2],scatter[0]),cross(scatter[0],scatter[1]));
        float area=cof[0][0]+cof[1][1]+cof[2][2];
        float trace=scatter[0][0]+scatter[1][1]+scatter[2][2];
        // Reject line-like and volumetric neighborhoods as well as isolated pairs.
        float spread=area/max(trace*trace,1e-6);
        float thickness=determinant(scatter)*trace/max(area*area,1e-6);
        float sheet=rim*smoothstep(0.08,0.18,spread)*(1.0-smoothstep(0.04,0.23,thickness));
        sheet*=1.0-smoothstep(2.0,5.0,near_weight);
        mat3 tangent=mat3(1.0)-cof/max(area,1e-6);
        squared+=pc.fit.w*sheet*2.5*support*support*tangent;
        // Compress the normal of a fast, essentially planar rim. Project the
        // covariance on both sides to keep the fitted ellipsoid positive definite.
        mat3 flatten_rim=mat3(1.0)-0.38*sheet*motion*(mat3(1.0)-tangent);
        squared=flatten_rim*squared*flatten_rim;
    }
    // Shrink only the optical footprint. Keeping its peak avoids a brighter, denser bead.
    // Hash the persistent particle index so the size follows the drop across voxels.
    float variation=variation_for(particle_ids[i]);
    float isolation=smoothstep(1.8*1.8,spray_reach*spray_reach,nearest2);
    float scale=1.0-isolation*(1.0-pc.support.z)*mix(0.75,1.25,variation);
    float split=motion*isolation*smoothstep(0.35,0.85,variation);
    scale*=1.0-0.16*split;
    squared*=scale*scale;
    mat3 metric=inverse(squared);
    // Pack the trailing optical drop in the unused lanes of the fitted kernel.
    vec3 trail=-velocity*inversesqrt(max(dot(velocity,velocity),1e-8))*d*(1.15+0.55*variation)*split;
    shapes[i]=Kernel(vec4(center,amplitude),vec4(sqrt(vec3(squared[0][0],squared[1][1],squared[2][2])),split),
                     vec4(metric[0],trail.x),vec4(metric[1],trail.y),vec4(metric[2],trail.z));
}

void scatter_kernel(Kernel k,uint lane) {
    ivec3 end=pc.volume_pass.xyz-1;
    vec3 voxel=pc.tank.xyz/vec3(end);
    ivec3 low=ivec3(ceil((k.center_weight.xyz-k.extent.xyz)/voxel));
    ivec3 high=ivec3(floor((k.center_weight.xyz+k.extent.xyz)/voxel));
    ivec3 dims=high-low+1;
    mat3 metric=mat3(k.row0.xyz,k.row1.xyz,k.row2.xyz);
    for(int idx=int(lane);idx<dims.x*dims.y*dims.z;idx+=64) {
        ivec3 v=low+ivec3(idx%dims.x,(idx/dims.x)%dims.y,idx/(dims.x*dims.y));
        vec3 delta=vec3(v)*voxel-k.center_weight.xyz;
        float shell=1.0-dot(delta,metric*delta);
        if(shell<=0.0) continue;
        float value=k.center_weight.w*shell*shell*shell;
        // Reflect missing kernel support at the closed tank walls. Boundary nodes receive both images.
        for(int a=0;a<3;a++) if(v[a]==0 || v[a]==end[a]) value*=2.0;
        v=end-abs(end-abs(v));
        atomicAdd(density[flatten(v,pc.volume_pass.xyz)],uint(round(fixed_point*value)));
    }
}

// The optical drop shares the primary particle trajectory; it costs one small
// scatter only when its peak can approach the visible surface threshold.
void scatter_spray(vec3 p,float split,vec3 offset,uint lane) {
    if(split<0.12) return;
    float r=pc.tank.w*mix(0.48,0.64,split);
    mat3 metric=mat3(1.0/(r*r));
    scatter_kernel(Kernel(vec4(p+offset,1.45*split),vec4(vec3(r),0),
        vec4(metric[0],0),vec4(metric[1],0),vec4(metric[2],0)),lane);
}

// Sum nearby, co-moving secondary samples. The second neighbor matters:
// a separated pair must not be drawn as a broad sheet.
void fit_entry(uint id) {
    EntrySample s=entry[id];
    if (s.position_age.w<=0.0) return;
    ivec3 c=cell(s.position_age.xyz);
    float weight=0.0, strongest=0.0;
    float reach=min(pc.fit.x,3.2)*pc.tank.w;
    for(int z=max(c.z-1,0);z<=min(c.z+1,pc.grid_count.z-1);++z)
    for(int y=max(c.y-1,0);y<=min(c.y+1,pc.grid_count.y-1);++y)
    for(int x=max(c.x-1,0);x<=min(c.x+1,pc.grid_count.x-1);++x) {
        uint next=splash_grid[flatten(ivec3(x,y,z),pc.grid_count.xyz)];
        while(next!=0u) {
            uint j=next-1u;
            if(j!=id) {
                vec3 offset=entry[j].position_age.xyz-s.position_age.xyz;
                vec3 dv=entry[j].velocity_level.xyz-s.velocity_level.xyz;
                float w=max(0.0,1.0-dot(offset,offset)/(reach*reach));
                w=w*w/(1.0+0.22*dot(dv,dv));
                weight+=w; strongest=max(strongest,w);
            }
            next=splash_grid[link_offset()+j];
        }
    }
    splash_grid[link_offset()+pc.grid_count.w+id]=floatBitsToUint(smoothstep(0.08,1.25,weight-strongest));
}

void scatter_entry(EntrySample s,uint id,uint lane) {
    float age=s.position_age.w;
    float breakup=1.0-uintBitsToFloat(splash_grid[link_offset()+pc.grid_count.w+id]);
    vec3 velocity=s.velocity_level.xyz;
    vec3 along=dot(velocity,velocity)>1e-8 ? normalize(velocity) : vec3(0,1,0);
    vec3 across=vec3(-along.z,0,along.x);
    across=dot(across,across)>1e-8 ? normalize(across) : vec3(1,0,0);
    vec3 normal=normalize(cross(along,across));
    vec3 r=pc.tank.w*mix(vec3(2.8,2.45,0.72),vec3(0.64),breakup);
    float detail=moving_detail(s.position_age.xyz,velocity);
    float variation=variation_for(id);
    float split=detail*breakup*smoothstep(0.35,0.85,variation);
    r.z*=1.0-0.32*detail*(1.0-breakup);
    r*=1.0-0.16*split;
    mat3 axes=mat3(along,across,normal);
    mat3 inverse_axes=mat3(along/r.x,across/r.y,normal/r.z);
    mat3 metric=inverse_axes*transpose(inverse_axes);
    mat3 scaled=mat3(axes[0]*r.x,axes[1]*r.y,axes[2]*r.z);
    mat3 squared=scaled*transpose(scaled);
    float fade=1.0-smoothstep(1.27,1.5,age);
    if (velocity.y<0.0) fade*=smoothstep(-0.02,0.12,s.position_age.y-s.velocity_level.w);
    Kernel k=Kernel(vec4(s.position_age.xyz,pc.support.w*fade*1.4),
        vec4(sqrt(vec3(squared[0][0],squared[1][1],squared[2][2])),0),
        vec4(metric[0],0),vec4(metric[1],0),vec4(metric[2],0));
    scatter_kernel(k,lane);
    scatter_spray(s.position_age.xyz,split*fade*pc.support.w,
                  -along*pc.tank.w*(1.15+0.55*variation)*split,lane);
}

void main() {
    uint group=gl_WorkGroupID.x+gl_WorkGroupID.y*gl_NumWorkGroups.x;
    uint i=group*64u+gl_LocalInvocationIndex;
    int pass=pc.volume_pass.w;
    if(pass==2) {
        if(group<uint(pc.grid_count.w)) {
            Kernel k=shapes[group];
            scatter_kernel(k,gl_LocalInvocationIndex);
            scatter_spray(k.center_weight.xyz,k.extent.w,vec3(k.row0.w,k.row1.w,k.row2.w),gl_LocalInvocationIndex);
            if(pc.support.w>0.0) {
                EntrySample s=entry[group]; // One workgroup per stable source ID.
                if(s.position_age.w>0.0) scatter_entry(s,group,gl_LocalInvocationIndex);
            }
        }
        return;
    }
    if(pass==3) {
        ivec3 n=pc.volume_pass.xyz;
        if(i>=n.x*n.y*n.z) return;
        ivec3 v=ivec3(int(i)%n.x,(int(i)/n.x)%n.y,int(i)/(n.x*n.y));
        imageStore(field,v,vec4(float(density[i])/fixed_point));
    } else if(i<uint(pc.grid_count.w)) {
        if(pass==0) {
            insert_particle(i);
            if(pc.support.w>0.0 && entry[i].position_age.w>0.0)
                splash_grid[link_offset()+i]=atomicExchange(splash_grid[flatten(cell(entry[i].position_age.xyz),pc.grid_count.xyz)],i+1u);
        } else {
            fit_kernel(i);
            if(pc.support.w>0.0) fit_entry(i);
        }
    }
}
