#[compute]
#version 450
layout(local_size_x=8,local_size_y=8) in;
layout(set=0,binding=0) uniform sampler3D fluid_field;
layout(set=0,binding=1) uniform sampler2D scene_depth;
layout(set=0,binding=2,rgba16f) uniform restrict image2D scene;
layout(set=0,binding=3,rgba16f) uniform restrict image2D background;
layout(set=0,binding=4) uniform sampler2D wave_mask;
layout(set=0,binding=5) uniform sampler2D sparkle_mask;
struct Spot {
    vec4 position_range, direction_cos, color_energy, falloff_specular, projector_right_scale;
};
layout(set=0,binding=6,std140) uniform TankBasis {
    mat3 tank_to_world;
    Spot spot_lights[2];
};
layout(set=0,binding=7,r32f) uniform restrict writeonly image2D focus_depth;
layout(set=0,binding=8) uniform sampler2D key_projector;
layout(push_constant,std430) uniform Camera {
    vec4 right,up,back; // camera axes; w components hold eye position
    vec4 scale_clip;   // world units per pixel, near, far
    vec4 tank;         // box dimensions and rest particle spacing
    vec4 frame;        // pass, width, height, first surface pixel
    vec4 optics;       // isovalue, refraction, absorption, highlight
    vec4 strokes;      // strength, simulation seconds, sampled animation curve, toon style
} pc;

float opaque_depth(ivec2 p) {
    return mix(pc.scale_clip.w,pc.scale_clip.z,texelFetch(scene_depth,p,0).r);
}
float value(vec3 uvw) { return textureLod(fluid_field,uvw,0).r; }

// Project a one-pixel camera offset onto the local tangent plane for anisotropic filtering.
vec2 surface_footprint(vec3 offset, vec3 n, float cosine) {
    vec3 tangent = offset - pc.back.xyz * (dot(n, offset) / max(cosine, 0.08));
    return (tank_to_world * tangent).xz;
}

vec3 surface_ink(vec3 hit, vec3 n, vec3 world_normal, float cosine) {
    const float tile_size = 4.4;
    vec2 dx = surface_footprint(pc.right.xyz * pc.scale_clip.x, n, cosine) / tile_size;
    vec2 dy = surface_footprint(-pc.up.xyz * pc.scale_clip.y, n, cosine) / tile_size;
    float t = pc.strokes.y;
    vec3 center = pc.tank.xyz * 0.5;
    vec3 world_hit = center + tank_to_world * (hit - center);
    vec2 uv = (world_hit.xz + 0.16 * world_normal.xz) / tile_size;
    vec2 warp = vec2(sin(5.8 * uv.y + 0.51 * t), cos(6.9 * uv.x - 0.38 * t));
    vec2 crest_uv = uv + 0.024 * warp + vec2(0.014, -0.009) * t;
    float crest = textureGrad(wave_mask, crest_uv, dx, dy).r;
    vec2 under_uv = uv * 0.71 - warp * 0.029 + vec2(0.29, 0.41) + vec2(-0.009, 0.016) * t;
    float under = textureGrad(wave_mask, under_uv, dx * 0.71, dy * 0.71).r;
    vec2 glint_uv = crest_uv * 0.78 + vec2(0.11, 0.07) - vec2(0.012, 0.006) * t;
    float glints = textureGrad(sparkle_mask, glint_uv, dx * 0.78, dy * 0.78).r;
    float ink = smoothstep(0.08, 0.96, crest);
    // Break the moving ridges into strokes longer than the occasional mask intersections.
    float phase = 0.5 + 0.25 * sin(dot(crest_uv, vec2(8.2, 4.1)))
                      + 0.25 * cos(dot(crest_uv, vec2(-4.7, 9.4)));
    float glint = smoothstep(mix(0.81, 0.51, pc.strokes.z), 0.98, glints);
    float stroke = smoothstep(0.32, 0.76, phase + 0.15 * under + 0.16 * glint);
    return vec3(under, ink, ink * stroke);
}

// Follow world gravity to the supporting tank face, even when the tank is tilted.
// An air gap anywhere in this column separates the visible surface from the pool.
float pool_support(vec3 hit) {
    vec3 down = transpose(tank_to_world) * vec3(0.0, -1.0, 0.0);
    float depth = length(pc.tank.xyz);
    for (int axis = 0; axis < 3; axis++) {
        if (abs(down[axis]) < 1e-6) continue;
        float wall = down[axis] < 0.0 ? 0.0 : pc.tank[axis];
        depth = min(depth, (wall - hit[axis]) / down[axis]);
    }
    vec3 dims = vec3(textureSize(fluid_field, 0));
    vec3 scale = (dims - 1.0) / (pc.tank.xyz * dims);
    int steps = max(1, int(ceil(depth / (0.75 * pc.tank.w))));
    vec3 stride = down * (depth / float(steps)) * scale;
    vec3 uv = (hit + depth * down) * scale + 0.5 / dims - 0.5 * stride;
    float weakest = pc.optics.x;
    for (int i = 0; i < steps; i++, uv -= stride) {
        weakest = min(weakest, value(uv));
        if (weakest <= 0.35 * pc.optics.x) return 0.0;
    }
    return smoothstep(0.35 * pc.optics.x, pc.optics.x, weakest);
}

struct SurfaceLight {
    vec3 diffuse, specular;
};

// Lit and shaded pigment share the same optical thickness and moving surface normals.
vec3 toon_water(vec3 through, vec3 hit, vec3 n, vec3 world_normal, float thickness,
                bool on_wall, float cosine, SurfaceLight key, SurfaceLight fill) {
    float depth = thickness * pc.optics.z;
    float deep = 1.0 - exp(-0.82 * depth);
    const vec3 luma = vec3(0.2126, 0.7152, 0.0722);
    float irradiance = dot(key.diffuse, luma);
    float sun = irradiance / (irradiance + 1.15);
    vec3 shade = mix(vec3(0.009, 0.095, 0.235), vec3(0.004, 0.046, 0.145), deep);
    shade *= 1.0 + 0.32 * (1.0 - exp(-fill.diffuse));
    vec3 teal = mix(vec3(0.015, 0.31, 0.43), vec3(0.009, 0.18, 0.32), deep);
    vec3 sunlit = mix(vec3(0.14, 0.86, 0.81), vec3(0.048, 0.60, 0.65), deep);
    // Overlapping ramps keep a continuous blue-to-teal shoulder as a wave turns into the light.
    vec3 pigment = mix(shade, teal, smoothstep(0.0, 0.54, sun));
    pigment = mix(pigment, sunlit, smoothstep(0.26, 0.83, sun));
    float opacity = (0.56 + 0.31 * deep) * smoothstep(0.0, 0.18, depth);
    vec3 body = mix(through, pigment, opacity);
    vec3 reflection = key.specular + fill.specular;
    if (on_wall) return body + reflection;

    float slope = smoothstep(0.04, 0.66, length(world_normal.xz));
    float grazing = (1.0 - cosine) * (1.0 - cosine);
    vec3 sky = mix(vec3(0.052, 0.21, 0.36), vec3(0.28, 0.71, 0.76), sun);
    body = mix(body, sky, 0.42 * grazing);
    float rim = (1.0 - smoothstep(0.06, 0.37, cosine)) * smoothstep(0.04, 0.52, world_normal.y);
    float accent = (0.13 + 0.31 * sun) * rim * clamp(pc.optics.w * 1.9, 0.0, 1.0);
    float coverage = pc.strokes.x * smoothstep(0.27, 0.66, world_normal.y) * smoothstep(0.08, 0.23, thickness);
    if (coverage > 0.0) coverage *= pool_support(hit);
    if (coverage > 0.0) {
        vec3 ink = surface_ink(hit, n, world_normal, cosine);
        body *= 1.0 - coverage * 0.07 * ink.x;
        body = mix(body, sky, coverage * 0.18 * ink.y);
        accent = max(accent, coverage * ink.z * (0.17 + 0.45 * sun + 0.14 * slope));
    }
    return mix(body, vec3(0.82, 0.96, 0.92), accent) + reflection;
}

SurfaceLight spot_light(Spot light, vec3 hit, vec3 normal, vec3 reflected, bool toon) {
    SurfaceLight unlit = SurfaceLight(vec3(0.0), vec3(0.0));
    if (light.color_energy.a <= 0.0) return unlit;
    vec3 to_light = light.position_range.xyz - hit;
    float dist = max(0.01, length(to_light));
    if (dist >= light.position_range.w) return unlit;
    vec3 dir = to_light / dist;
    float cone_cos = dot(-dir, light.direction_cos.xyz);
    float facing = dot(normal, dir);
    if (cone_cos <= light.direction_cos.w || facing <= 0.0) return unlit;

    float rim = max(0.0001, (1.0 - cone_cos) / max(0.0001, 1.0 - light.direction_cos.w));
    float cone = 1.0 - pow(rim, 1.0 / max(0.01, light.falloff_specular.y));
    float range_fade = 1.0 - pow(dist / light.position_range.w, 4.0);
    float energy = light.color_energy.a * cone * range_fade * range_fade * pow(dist, -light.falloff_specular.x);
    float highlight = max(0.0, dot(reflected, dir));
    float glint = toon ? 0.22 * pow(highlight, 16.0) + 0.39 * pow(highlight, 72.0)
                       : 0.27 * pow(highlight, 12.0) + 0.65 * pow(highlight, 96.0);
    vec3 radiance = light.color_energy.rgb * energy;
    if (light.projector_right_scale.w > 0.0) {
        // Godot's spot shadow projection uses +X right; the projector atlas flips Y.
        vec3 right = light.projector_right_scale.xyz;
        vec3 up = cross(right, light.direction_cos.xyz);
        vec2 uv = 0.5 + vec2(dot(-dir, right), dot(dir, up)) * (light.projector_right_scale.w / cone_cos);
        vec4 aperture = textureLod(key_projector, uv, 0.0);
        radiance *= aperture.rgb * aperture.a;
    }
    return SurfaceLight(radiance * facing, radiance * glint * pc.optics.w * light.falloff_specular.z);
}

void main() {
    ivec2 p=ivec2(gl_GlobalInvocationID.xy), size=ivec2(pc.frame.yz);
    int split=int(pc.frame.w);
    if(p.x<split || any(greaterThanEqual(p,size))) return;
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
    bool toon = pc.strokes.w > 0.5;
    vec3 world_normal=tank_to_world*n;
    vec3 reflected=tank_to_world*reflect(-pc.back.xyz,n);
    vec3 hit = origin + direction * front;
    vec3 center = 0.5 * pc.tank.xyz;
    vec3 world_hit = center + tank_to_world * (hit - center);
    vec2 bend=vec2(-dot(n,pc.right.xyz),dot(n,pc.up.xyz))*(pc.optics.y*min(1.0,thickness))/pc.scale_clip.xy;
    if (toon) bend *= 0.23;
    ivec2 sample_at=clamp(p+ivec2(round(bend)),ivec2(0),size-1);
    if(sample_at.x<split || opaque_depth(sample_at)<front) sample_at=p;
    vec3 through = imageLoad(background,sample_at).rgb;
    SurfaceLight key = spot_light(spot_lights[0], world_hit, world_normal, reflected, toon);
    SurfaceLight fill = spot_light(spot_lights[1], world_hit, world_normal, reflected, toon);
    vec3 color;
    if (toon) {
        color = toon_water(through, hit, n, world_normal, thickness, on_wall, cosine, key, fill);
    } else {
        float fresnel=0.0204+0.9796*pow(1.0-cosine,5.0);
        vec3 sky=mix(vec3(0.045,0.12,0.18),vec3(0.66,0.91,1.08),smoothstep(-0.48,0.42,reflected.y));
        vec3 trans=exp(-vec3(2.00,0.84,0.54)*thickness*pc.optics.z);
        vec3 deep=vec3(0.017,0.33,0.46)*(0.70+0.30*max(world_normal.y,0.0));
        vec3 water=through*trans+deep*(1.0-trans);
        color=mix(water,sky,fresnel);
        color += (key.diffuse + fill.diffuse) * (0.06 + 0.16 * color) + key.specular + fill.specular;
    }
    vec4 original=imageLoad(background,p);
    float coverage=smoothstep(0.0,max(0.016,pc.scale_clip.y*2.0),thickness);
    if (coverage > 0.15 && any(greaterThan(imageSize(focus_depth), ivec2(1)))) {
        float z = (pc.scale_clip.w - front) / (pc.scale_clip.w - pc.scale_clip.z);
        imageStore(focus_depth, p, vec4(z));
    }
    imageStore(scene,p,vec4(mix(original.rgb,color,coverage),original.a));
}
