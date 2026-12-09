#[compute]
#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(set = 0, binding = 0, rgba16f) uniform restrict image2D scene;
layout(set = 0, binding = 1) uniform sampler2D scene_depth;
layout(set = 0, binding = 3, r32f) uniform restrict image2D focus_depth;
layout(set = 0, binding = 2, rgba16f) uniform restrict image2D transmission;
layout(push_constant, std430) uniform PaneView {
    mat4 clip_to_tank;
    vec4 tank_size; // w: -1 copies the source color, 0 shades the front, 1 shades the rear
    vec4 world_x, world_y, world_z; // basis columns in xyz, world translation in w
} pc;

const int transmission_scale = 4;
const float wall = 0.14;
const float bevel = 0.032;
const float base_thickness = 0.24;
const int outer_face = 0, inner_face = 1, outer_bevel = 2, inner_bevel = 3, rim_top = 4, base_edge = 5;

struct Hit {
    float depth;
    vec3 normal;
    float seam_distance;
    int face;
};

// Each side is mitered into the next: at offset d, it extends d beyond either interior corner.
// The five planes describe a solid glass wall cross section with a flat top and two chamfers.
void test_face(inout Hit nearest, vec3 origin, vec3 ray, vec3 outward, float boundary,
               int across, float low_y, float high_y, vec3 normal, float plane, int face) {
    float facing = dot(normal, ray);
    if (facing >= -1e-5) return;
    float t = (plane - dot(normal, origin)) / facing;
    if (t < 0.0 || t >= nearest.depth) return;
    vec3 p = origin + ray * t;
    float offset = dot(p, outward) - boundary;
    float width = pc.tank_size[across];
    if (p.y < low_y || p.y > high_y || p[across] < -offset || p[across] > width + offset) return;
    if (face == rim_top && (offset < bevel || offset > wall - bevel)) return;
    nearest = Hit(t, normalize(normal), min(p[across], width - p[across]) + offset, face);
}

// From above the base is behind the water. From below the polished underside covers the water.
void test_base(inout Hit nearest, vec3 origin, vec3 ray, bool rear) {
    vec3 normal = vec3(0.0, rear ? 1.0 : -1.0, 0.0);
    if (dot(normal, ray) >= -1e-5) return;
    float height = rear ? 0.0 : -base_thickness;
    float t = (height - origin.y) / ray.y;
    if (t < 0.0 || t >= nearest.depth) return;
    vec2 point = (origin + ray * t).xz;
    float overhang = rear ? wall : wall - bevel;
    vec2 edge = min(point, pc.tank_size.xz - point) + overhang;
    float seam_distance = min(edge.x, edge.y);
    if (seam_distance >= 0.0)
        nearest = Hit(t, normal, seam_distance, rear ? inner_face : outer_face);
}

float highlight_ramp(float light, float aa) {
    return 0.32 * smoothstep(0.19 - aa, 0.19 + aa, light)
         + 0.32 * smoothstep(0.49 - aa, 0.49 + aa, light)
         + 0.36 * smoothstep(0.78 - aa, 0.78 + aa, light);
}

void copy_transmission(ivec2 pixel, ivec2 scene_size) {
    if (any(greaterThanEqual(pixel, imageSize(transmission)))) return;
    ivec2 start = pixel * transmission_scale;
    ivec2 end = min(start + transmission_scale, scene_size);
    vec3 sum = vec3(0.0);
    for (int y = start.y; y < end.y; y++)
    for (int x = start.x; x < end.x; x++)
        sum += imageLoad(scene, ivec2(x, y)).rgb;
    imageStore(transmission, pixel, vec4(sum / float((end.x - start.x) * (end.y - start.y)), 1.0));
}

vec3 soft_transmission(ivec2 pixel, ivec2 size, float pane_depth, vec3 clear) {
    // Center the filter on the original pixel, with no refractive offset.
    vec2 pos = (vec2(pixel) + 0.5) / float(transmission_scale) - 0.5;
    ivec2 center = ivec2(round(pos));
    vec2 offset = pos - vec2(center);
    vec2 low = 0.5 - offset;
    vec2 high = 0.5 + offset;
    vec2 weights[3] = vec2[3](0.5 * low * low, 0.75 - offset * offset, 0.5 * high * high);
    ivec2 limit = imageSize(transmission) - 1;
    vec3 blur = vec3(0.0);
    float total = 0.0;
    for (int y = 0; y < 3; y++)
    for (int x = 0; x < 3; x++) {
        ivec2 sample_at = clamp(center + ivec2(x - 1, y - 1), ivec2(0), limit);
        ivec2 depth_at = min(sample_at * transmission_scale + transmission_scale / 2, size - 1);
        float depth = 1.0 - texelFetch(scene_depth, depth_at, 0).r;
        if (depth + 0.0015 < pane_depth) continue;
        float weight = weights[x].x * weights[y].y;
        blur += imageLoad(transmission, sample_at).rgb * weight;
        total += weight;
    }
    return total > 0.0 ? blur / total : clear;
}

// Each pair of opposite silhouette edges is parallel to one of the tank axes.
// Its support planes contain the view ray, so both panes agree on the contour.
float contour_distance(vec3 centered, vec3 extent, vec3 plane_normal) {
    float span = length(plane_normal);
    return span < 0.0001 ? 100.0 :
        (dot(abs(plane_normal), extent) - abs(dot(plane_normal, centered))) / span;
}

float round_min(float a, float b) {
    const float radius = 1.15;
    float h = max(radius - abs(a - b), 0.0);
    return min(a, b) - h * h / (4.0 * radius);
}

struct Frost {
    float density;
    vec3 tint;
};

float frost_grain(vec3 point) {
    vec3 cell = floor(point);
    vec3 f = fract(point);
    f = f*f*(3.0 - 2.0*f);
    // Smooth 3D value noise for small variations in the polished-to-frosted transition.
    const vec3 step_id = vec3(1.0, 59.0, 157.0);
    float seed = dot(cell, step_id);
    vec4 corners = seed + vec4(0.0, step_id.y, step_id.z, step_id.y + step_id.z);
    vec4 a = fract(sin(corners) * 43758.5453);
    vec4 b = fract(sin(corners + 1.0) * 43758.5453);
    vec4 x = mix(a, b, f.x);
    return mix(mix(x.x, x.y, f.y), mix(x.z, x.w, f.y), f.z) - 0.5;
}

Frost contour_frost(vec3 hit, Hit pane, vec3 local_view, mat3 tank_to_world) {
    vec3 extent = 0.5 * pc.tank_size.xyz + vec3(wall, 0.5 * base_thickness, wall);
    vec3 centered = hit - 0.5 * (pc.tank_size.xyz - vec3(0.0, base_thickness, 0.0));
    float dx = contour_distance(centered, extent, vec3(0.0, local_view.z, -local_view.y));
    float dy = contour_distance(centered, extent, vec3(-local_view.z, 0.0, local_view.x));
    float dz = contour_distance(centered, extent, vec3(local_view.y, -local_view.x, 0.0));
    float distance = max(0.0, round_min(round_min(dx, dy), dz));
    const float width_scale = 0.84;
    if (distance > 2.8 * width_scale) return Frost(0.0, vec3(0.0));

    // A low-frequency color field anchored to the tank. View incidence moves the
    // cool and rose portions along the contour without shifting the transmitted scene.
    vec3 p = (centered - local_view * dot(centered, local_view)) / extent.y;
    float sky = (tank_to_world * p).y;
    vec3 material_pos = centered / extent;
    float mottling = frost_grain(3.3*material_pos + vec3(4.0)) + 0.24*frost_grain(10.0*material_pos);
    float phase = 2.7*p.x - 1.7*p.z + 1.4*p.y + 2.3*local_view.x + 0.9*local_view.y + 1.4*mottling;
    float lobe = sin(phase + 0.65 * sin(2.4*p.y - 1.1*p.z));
    float width = 1.66 + 0.34*lobe + 0.48*smoothstep(0.15, 0.95, abs(sky)) + 0.45*mottling;
    float depth = distance / (width * width_scale);
    float density = 1.0 - smoothstep(0.03, 1.0, depth);
    if (abs(pane.normal.y) < 0.5) {
        float edge = min(pane.seam_distance, min(hit.y + base_thickness, pc.tank_size.y - hit.y));
        density *= 1.0 - 0.24 * smoothstep(1.0, 2.2, edge);
    }
    if (density <= 0.0) return Frost(0.0, vec3(0.0));
    float light = smoothstep(-0.88, 0.90, sin(2.6*p.x + 1.4*p.z - 2.3*p.y + 1.8*local_view.z) + 0.6*mottling);
    vec3 pearl = mix(vec3(0.53, 0.45, 0.40), vec3(0.33, 0.53, 0.65), smoothstep(0.05, 0.85, sky));
    pearl = mix(pearl, vec3(0.70, 0.83, 0.64), smoothstep(0.1, 0.95, -sky));
    pearl = mix(pearl, vec3(0.76, 0.87, 0.80), 0.62 * light * abs(clamp(sky, -1.0, 1.0)));
    pearl *= 0.64 + 0.42*light + 0.12*mottling;
    float opal = sin(3.8*p.x + 2.1*p.z - 2.9*p.y + 1.9*local_view.x + mottling);
    vec3 glint = mix(vec3(0.22, 0.60, 0.70), vec3(0.36, 0.79, 0.66), smoothstep(-0.35, 0.55, -sky));
    pearl = mix(pearl, glint, 0.52 * smoothstep(0.36, 0.97, opal));
    pearl += vec3(0.16, 0.14, 0.10) * light * smoothstep(0.32, 0.92, -sky);
    vec3 shoulder = mix(vec3(0.27, 0.095, 0.15), vec3(0.055, 0.36, 0.39), smoothstep(-0.45, 0.80, lobe));
    shoulder = mix(shoulder, pearl, 0.08 + 0.56 * (1.0 - smoothstep(0.0, 1.0, abs(lobe))));
    shoulder = mix(shoulder, vec3(0.16, 0.26, 0.43), smoothstep(0.35, 1.0, sky) * 0.62);
    float color_shift = smoothstep(0.09, 0.63, depth);
    return Frost(density, mix(pearl, shoulder, color_shift));
}

vec3 polish_normal(vec3 hit, Hit pane) {
    if (pane.face == outer_bevel || pane.face == inner_bevel) {
        // The intersection stays on the chamfer. The shading normal turns continuously
        // between its adjoining wall and cap, including the underside of the base.
        vec3 side = normalize(vec3(pane.normal.x, 0.0, pane.normal.z));
        float from_cap = pane.normal.y > 0.0 ? pc.tank_size.y - hit.y : hit.y + base_thickness;
        float angle = 1.5707963 * clamp(1.0 - from_cap / bevel, 0.0, 1.0);
        return side * cos(angle) + vec3(0.0, sign(pane.normal.y) * sin(angle), 0.0);
    }
    if (pane.face == outer_face && abs(pane.normal.y) < 0.5) {
        // Share the bisecting normal at the miter between two upright panes.
        vec3 adjacent = abs(pane.normal.x) > 0.5
            ? vec3(0.0, 0.0, sign(hit.z - 0.5 * pc.tank_size.z))
            : vec3(sign(hit.x - 0.5 * pc.tank_size.x), 0.0, 0.0);
        float corner = 1.0 - smoothstep(0.0, 0.10, pane.seam_distance);
        return normalize(pane.normal + corner * adjacent);
    }
    return pane.normal;
}

float softbox(vec2 offset, vec2 half_size, float travel) {
    if (travel <= 0.0) return 0.0;
    float distance = length(max(abs(offset) - half_size, vec2(0.0)));
    return 1.0 - smoothstep(0.0, 0.18 + 0.065 * travel, distance);
}

float reflected_strip(vec3 point, vec3 normal, vec3 view) {
    // Two finite reflection cards in world space, one overhead and a weaker upright fill.
    vec3 ray = reflect(-view, normal);
    float key = 0.0, fill = 0.0;
    if (ray.y > 0.04) {
        float t = (8.55 - point.y) / ray.y;
        key = softbox(point.xz + ray.xz*t - vec2(3.30, 2.45), vec2(0.27, 1.30), t);
    }
    if (ray.z > 0.04) {
        float t = (9.40 - point.z) / ray.z;
        fill = softbox(point.xy + ray.xy*t - vec2(4.45, 4.45), vec2(0.20, 0.92), t);
    }
    return smoothstep(0.0, 0.14, dot(normal, view)) * max(key, 0.50 * fill);
}

vec3 shade_glass(vec3 through, vec3 hit, mat3 tank_to_world, vec3 view, Hit pane, Frost frost,
                 float layer_weight, float footprint, bool rear, out float focus_coverage) {
    vec3 n = tank_to_world * pane.normal;
    float grazing = 1.0 - clamp(dot(n, view), 0.0, 1.0);
    float facet = highlight_ramp(0.34 + 0.42*dot(n, normalize(vec3(-0.4, 0.84, 0.37))) + 0.18*grazing, 0.085);
    float base_tint = 0.10 + 0.055*grazing;
    vec3 color = mix(through, vec3(0.10, 0.155, 0.21), base_tint * layer_weight);
    float facing = 0.80 + 0.17*dot(n, normalize(vec3(-0.7, 0.25, 0.6)));
    focus_coverage = 0.78 * frost.density * layer_weight;
    color = mix(color, frost.tint * facing, focus_coverage);

    // Only physical cuts pick up a narrow colored highlight inside the clear aperture.
    if (pane.face < outer_bevel && (abs(pane.normal.y) > 0.5 || rear)) return color;
    float joint_distance = min(pane.seam_distance, max(pc.tank_size.y - hit.y, 0.0));
    float seam = 1.0 - smoothstep(0.02, 0.090 + footprint, joint_distance);
    float shoulder = 1.0 - smoothstep(0.0, 0.24 + footprint, joint_distance);
    if (pane.face < outer_bevel && shoulder <= 0.0) return color;
    vec3 polished = tank_to_world * polish_normal(hit, pane);
    vec3 point = tank_to_world * hit + vec3(pc.world_x.w, pc.world_y.w, pc.world_z.w);
    float glint = reflected_strip(point, polished, view);
    if (pane.face == outer_bevel || pane.face == inner_bevel) {
        // Filter over the normal change across a display pixel on the curved cut.
        vec3 dy = vec3(0.0, min(1.5 * footprint, 0.5 * bevel), 0.0);
        vec3 lo = tank_to_world * polish_normal(hit - dy, pane);
        vec3 hi = tank_to_world * polish_normal(hit + dy, pane);
        glint = 0.5 * glint + 0.25 * (reflected_strip(point, lo, view) + reflected_strip(point, hi, view));
    }
    // The crown of the lip is subpixel at normal play distance. Give its reflection
    // a short falloff down the polished edge so the moving highlight stays continuous.
    float lip = 1.0 - smoothstep(0.02, 0.13 + footprint, pc.tank_size.y - hit.y);
    if (lip > 0.0 && pane.face != rim_top)
        glint = max(glint, 0.78 * lip * reflected_strip(point, tank_to_world[1], view));
    glint *= 1.0 - 0.75 * frost.density * frost.density;
    float phase = 0.70*view.x - 0.43*view.z + 0.32*polished.x - 0.20*polished.z + 0.45*grazing
                + dot(hit / pc.tank_size.xyz, vec3(0.42, 0.48, -0.34));
    float hue = 0.5 + 0.5 * sin(6.283185 * phase);
    vec3 cut = mix(vec3(0.12, 0.082, 0.24), vec3(0.035, 0.31, 0.36), hue);
    cut = mix(cut, vec3(0.50, 0.28, 0.32), smoothstep(0.65, 1.0, sin(3.7*phase)) * facet);
    cut *= 0.61 + 0.46 * facet;
    if (pane.face == rim_top || pane.face == outer_bevel)
        cut += vec3(0.12, 0.19, 0.22) * (0.5 + 0.5 * facet);
    float pearl_on_cut = pane.face < outer_bevel ? 0.26 : 0.67;
    cut = mix(cut, frost.tint * facing, pearl_on_cut * frost.density);
    vec3 glint_color = mix(vec3(1.04, 0.91, 0.82), vec3(0.75, 0.99, 1.04), hue);
    cut = mix(cut, glint_color, 0.96 * glint);
    float coverage = pane.face < outer_bevel ? seam * 0.66 + shoulder * 0.18 : (pane.face == base_edge ? 0.28 : 0.86);
    focus_coverage = mix(focus_coverage, 1.0, coverage * layer_weight);
    return mix(color, cut, coverage * layer_weight);
}

void main() {
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    ivec2 size = imageSize(scene);
    if (any(greaterThanEqual(pixel, size))) return;
    if (pc.tank_size.w < 0.0) {
        copy_transmission(pixel, size);
        return;
    }

    // The corrected orthographic projection includes the framebuffer Y flip and reversed Z.
    vec2 pixel_size = 2.0 / vec2(size);
    vec2 ndc = (vec2(pixel) + 0.5) * pixel_size - 1.0;
    vec3 origin = (pc.clip_to_tank * vec4(ndc, 1.0, 1.0)).xyz;
    vec3 ray = -pc.clip_to_tank[2].xyz;
    vec3 tank = pc.tank_size.xyz;
    bool rear = pc.tank_size.w > 0.5;
    Hit nearest = Hit(1.0, vec3(0.0), 0.0, -1);
    test_base(nearest, origin, ray, rear);
    vec3 up = vec3(0.0, 1.0, 0.0);
    for (int axis = 0; axis <= 2; axis += 2) {
        float side = ray[axis] <= 0.0 ? 1.0 : -1.0;
        if (rear) side = -side;
        vec3 outward = vec3(0.0);
        outward[axis] = side;
        float boundary = side > 0.0 ? tank[axis] : 0.0;
        int across = 2 - axis;
        float shoulder = tank.y - bevel;
        if (rear)
            test_face(nearest, origin, ray, outward, boundary, across, 0.0, shoulder,
                      -outward, -boundary, inner_face);
        else {
            test_face(nearest, origin, ray, outward, boundary, across, 0.0, shoulder,
                      outward, boundary + wall, outer_face);
            test_face(nearest, origin, ray, outward, boundary, across, bevel - base_thickness, 0.0,
                      outward, boundary + wall, base_edge);
            test_face(nearest, origin, ray, outward, boundary, across, -base_thickness, bevel - base_thickness,
                      outward - up, boundary + wall + base_thickness - bevel, outer_bevel);
        }
        test_face(nearest, origin, ray, outward, boundary, across, shoulder, tank.y,
                  up + outward, shoulder + boundary + wall, outer_bevel);
        test_face(nearest, origin, ray, outward, boundary, across, shoulder, tank.y,
                  up - outward, shoulder - boundary, inner_bevel);
        test_face(nearest, origin, ray, outward, boundary, across, tank.y - 0.0001, tank.y + 0.0001,
                  up, tank.y, rim_top);
    }
    if (nearest.face < 0 || nearest.depth >= 1.0 - texelFetch(scene_depth, pixel, 0).r) return;

    mat3 tank_to_world = mat3(pc.world_x.xyz, pc.world_y.xyz, pc.world_z.xyz);
    vec3 hit = origin + ray * nearest.depth;
    vec3 n = tank_to_world * nearest.normal;
    vec3 local_view = -normalize(ray);
    vec3 view = tank_to_world * local_view;
    float cosine = clamp(dot(n, view), 0.0, 1.0);
    float footprint = min(length(pc.clip_to_tank[1].xyz) / float(size.y) / max(cosine, 0.12), 0.07);
    Frost frost = contour_frost(hit, nearest, local_view, tank_to_world);
    float layer_weight = 1.0;
    if (rear) {
        // The back wall seen through the open mouth is the only glass on that ray.
        // Elsewhere it contributes just a trace underneath the water and front glass.
        float top_t = ray.y < -0.0001 ? (tank.y - origin.y) / ray.y : -1.0;
        vec2 entry = (origin + top_t * ray).xz;
        vec2 inside = min(entry, tank.xz - entry);
        float opening = top_t >= 0.0 && top_t <= nearest.depth + 0.0001
            ? smoothstep(-wall - bevel, -bevel, min(inside.x, inside.y)) : 0.0;
        layer_weight = nearest.face >= outer_bevel ? 1.0 : mix(0.12, 1.0, opening);
    }
    vec4 clear = imageLoad(scene, pixel);
    vec3 through = clear.rgb;
    if (frost.density * layer_weight > 0.002)
        through = mix(through, soft_transmission(pixel, size, nearest.depth, through), frost.density * layer_weight);
    float focus_coverage;
    vec3 color = shade_glass(through, hit, tank_to_world, view, nearest, frost, layer_weight, footprint, rear, focus_coverage);
    // Clear panes leave the transmitted subject in focus. The rim and denser frost have their own depth.
    if (focus_coverage > 0.28 && any(greaterThan(imageSize(focus_depth), ivec2(1)))) {
        float z = max(1.0 - nearest.depth, imageLoad(focus_depth, pixel).r);
        imageStore(focus_depth, pixel, vec4(z));
    }
    imageStore(scene, pixel, vec4(color, clear.a));
}
