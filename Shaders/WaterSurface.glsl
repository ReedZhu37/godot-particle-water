#[compute]
#version 450
layout(local_size_x=8,local_size_y=8) in;
layout(set=0,binding=0) uniform sampler3D fluid_field;
layout(set=0,binding=1) uniform sampler2D scene_depth;
layout(set=0,binding=2,rgba16f) uniform restrict image2D scene;
layout(set=0,binding=3,rgba16f) uniform restrict image2D background;
layout(set=0,binding=4) uniform sampler2D wave_mask;
layout(push_constant,std430) uniform Camera {
    vec4 right,up,back; // camera axes; w components hold eye position
    vec4 scale_clip;   // world units per pixel, near, far
    vec4 tank;         // box dimensions and rest particle spacing
    vec4 frame;        // pass, width, height, toon style
    vec4 optics;       // isovalue, refraction, absorption, highlight
    vec4 strokes;      // strength, simulation seconds
} pc;

float opaque_depth(ivec2 p) {
    return mix(pc.scale_clip.w,pc.scale_clip.z,texelFetch(scene_depth,p,0).r);
}
float value(vec3 uvw) { return textureLod(fluid_field,uvw,0).r; }

// Sample the artist's tile on the reconstructed surface, using the simulation clock when UVs move.
float surface_strokes(vec3 hit, vec3 n, float thickness, float cosine) {
    const float tile_size = 4.4;
    vec2 uv = (hit.xz + 0.12 * n.xz + vec2(0.0, 0.23 * hit.y)) / tile_size;
    uv += pc.strokes.y * vec2(0.018, -0.012);
    float texels_per_pixel = float(textureSize(wave_mask, 0).x) * pc.scale_clip.y / tile_size;
    float lod = log2(max(1.0, texels_per_pixel / max(cosine, 0.14)));
    float ink = textureLod(wave_mask, uv, lod).r;
    return ink * mix(0.67, 0.98, smoothstep(0.09, 0.52, length(n.xz)))
               * smoothstep(0.33, 0.70, n.y) * smoothstep(0.08, 0.23, thickness);
}

// Flat pigment bands follow optical thickness. The free surface alone receives painted accents.
vec3 toon_water(vec3 through, vec3 hit, vec3 n, float thickness, bool on_wall, float cosine, float highlight) {
    float depth = thickness * pc.optics.z;
    float deep_band = smoothstep(0.48, 0.66, depth);
    vec3 pigment = mix(vec3(0.085, 0.73, 0.74), vec3(0.012, 0.31, 0.55), deep_band);
    float opacity = (0.38 + 0.44 * deep_band) * smoothstep(0.0, 0.07, depth);
    vec3 body = mix(through, pigment, opacity);
    if (on_wall) return body;

    float top = smoothstep(0.46, 0.60, n.y);
    body = mix(body, vec3(0.08, 0.69, 0.80), top * 0.62);
    float rim = (1.0 - smoothstep(0.12, 0.27, cosine)) * smoothstep(0.0, 0.42, n.y);
    float shine = smoothstep(0.945, 0.975, highlight);
    float accent = max(0.78 * rim, shine) * clamp(pc.optics.w * 1.9, 0.0, 1.0);
    accent = max(accent, pc.strokes.x * surface_strokes(hit, n, thickness, cosine));
    return mix(body, vec3(0.83, 0.98, 1.0), accent);
}

void main() {
    ivec2 p=ivec2(gl_GlobalInvocationID.xy), size=ivec2(pc.frame.yz);
    if(any(greaterThanEqual(p,size))) return;
    if(pc.frame.x<0.5) { imageStore(background,p,imageLoad(scene,p)); return; }
    float iso=pc.optics.x;

    vec2 xy=(vec2(p)+0.5-0.5*vec2(size))*pc.scale_clip.xy;
    vec3 origin=vec3(pc.right.w,pc.up.w,pc.back.w)+pc.right.xyz*xy.x-pc.up.xyz*xy.y;
    vec3 direction=-pc.back.xyz,wall_normal=pc.back.xyz;
    float start=pc.scale_clip.z,end=opaque_depth(p);
    for(int k=0;k<3;k++) {
        if(abs(direction[k])<1e-6) {
            if(origin[k]<0.0 || origin[k]>pc.tank[k]) return;
        } else {
            float a=-origin[k]/direction[k],b=(pc.tank[k]-origin[k])/direction[k];
            if(min(a,b)>start) {
                start=min(a,b); wall_normal=vec3(0); wall_normal[k]=-sign(direction[k]);
            }
            end=min(end,max(a,b));
        }
    }
    if(start>=end) return;
    vec3 dims=vec3(textureSize(fluid_field,0));
    vec3 scale=(dims-1.0)/(pc.tank.xyz*dims);
    vec3 uv0=(origin+direction*start)*scale+0.5/dims;
    vec3 ray=direction*scale;
    // Accumulate only intervals above the isovalue. Air gaps and opaque geometry contribute no thickness.
    int steps=max(1,int(ceil((end-start)/(pc.tank.w*0.24))));
    float step_z=(end-start)/float(steps);
    float prev=value(uv0),front=prev>=iso ? start : -1.0,thickness=0.0;
    bool on_wall=front>=0.0;
    for(int i=1;i<=steps;i++) {
        float dist=float(i)*step_z;
        float next=value(uv0+ray*dist);
        if(prev>=iso && next>=iso) thickness+=step_z;
        else if((prev>=iso)!=(next>=iso)) {
            float t=clamp((iso-prev)/(next-prev),0.0,1.0);
            thickness+=step_z*(next>=iso ? 1.0-t : t);
            if(front<0.0) front=start+dist-step_z+t*step_z;
        }
        prev=next;
    }
    if(front<0.0 || thickness<=0.0) return;
    vec3 n=wall_normal;
    if(!on_wall) {
        vec3 uv=uv0+ray*(front-start),texel=1.0/dims;
        vec3 gradient=vec3(value(uv+vec3(texel.x,0,0))-value(uv-vec3(texel.x,0,0)),
                           value(uv+vec3(0,texel.y,0))-value(uv-vec3(0,texel.y,0)),
                           value(uv+vec3(0,0,texel.z))-value(uv-vec3(0,0,texel.z)));
        gradient*=(dims-1.0)/pc.tank.xyz;
        n=dot(gradient,gradient)>1e-10 ? -normalize(gradient) : pc.back.xyz;
    }
    float cosine=clamp(dot(n,pc.back.xyz),0.0,1.0);
    bool toon = pc.frame.w > 0.5;
    vec3 reflected=reflect(-pc.back.xyz,n);
    vec3 light_dir = toon ? vec3(-0.59, 0.73, -0.35) : vec3(-0.36, 0.69, -0.62);
    float highlight=max(0.0,dot(reflected,normalize(light_dir)));
    vec2 bend=vec2(-dot(n,pc.right.xyz),dot(n,pc.up.xyz))*(pc.optics.y*min(1.0,thickness))/pc.scale_clip.xy;
    if (toon) bend *= 0.23;
    ivec2 sample_at=clamp(p+ivec2(round(bend)),ivec2(0),size-1);
    if(opaque_depth(sample_at)<front) sample_at=p;
    vec3 through = imageLoad(background,sample_at).rgb;
    vec3 color;
    if (toon) {
        color = toon_water(through, origin + direction * front, n, thickness, on_wall, cosine, highlight);
    } else {
        float fresnel=0.0204+0.9796*pow(1.0-cosine,5.0);
        vec3 sky=mix(vec3(0.045,0.12,0.18),vec3(0.66,0.91,1.08),smoothstep(-0.48,0.42,reflected.y));
        float glint=0.27*pow(highlight,12.0)+0.65*pow(highlight,96.0);
        vec3 trans=exp(-vec3(2.00,0.84,0.54)*thickness*pc.optics.z);
        vec3 deep=vec3(0.017,0.33,0.46)*(0.70+0.30*max(n.y,0.0));
        vec3 water=through*trans+deep*(1.0-trans);
        color=mix(water,sky,fresnel)+glint*vec3(0.79,0.91,1.0)*pc.optics.w;
    }
    vec4 original=imageLoad(background,p);
    float coverage=smoothstep(0.0,max(0.016,pc.scale_clip.y*2.0),thickness);
    imageStore(scene,p,vec4(mix(original.rgb,color,coverage),original.a));
}
