#[compute]
#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(set = 0, binding = 0, rgba16f) uniform restrict image2D scene;
layout(set = 0, binding = 1, rgba16f) uniform restrict image2D source;
layout(set = 0, binding = 2, r32f) uniform restrict image2D composed_depth;
layout(set = 0, binding = 3) uniform sampler2D opaque_depth;
layout(push_constant, std430) uniform Camera {
    vec4 focus; // far plane, clip span, focus distance, half-width of sharp region
    vec4 blur;  // maximum radius in pixels, comparison split, pass
} pc;

const vec2 aperture[16] = vec2[](
    vec2(0.36, 0.00), vec2(0.00, 0.36), vec2(-0.36, 0.00), vec2(0.00, -0.36),
    vec2(0.48, 0.48), vec2(-0.48, 0.48), vec2(-0.48, -0.48), vec2(0.48, -0.48),
    vec2(0.87, 0.36), vec2(0.36, 0.87), vec2(-0.36, 0.87), vec2(-0.87, 0.36),
    vec2(-0.87, -0.36), vec2(-0.36, -0.87), vec2(0.36, -0.87), vec2(0.87, -0.36)
);

float defocus(float distance) {
    return smoothstep(pc.focus.w, pc.focus.w + 3.15, abs(distance - pc.focus.z));
}

void main() {
    ivec2 p = ivec2(gl_GlobalInvocationID.xy);
    ivec2 size = imageSize(scene);
    if (any(greaterThanEqual(p, size))) return;
    if (pc.blur.z < 0.5) {
        imageStore(composed_depth, p, vec4(0.0));
        return;
    }
    if (pc.blur.z < 1.5) {
        float z = max(imageLoad(composed_depth, p).r, texelFetch(opaque_depth, p, 0).r);
        float distance = pc.focus.x - pc.focus.y * z;
        imageStore(source, p, vec4(imageLoad(scene, p).rgb, distance));
        return;
    }

    vec4 center = imageLoad(source, p);
    float radius = pc.blur.x * defocus(center.a);
    if (radius < 0.75) return;

    // Keep filter taps on their side of the comparison, even when one side is a pixel wide.
    int split = int(pc.blur.y);
    int left = p.x < split ? 0 : split;
    int right = p.x < split ? split - 1 : size.x - 1;
    vec3 sum = center.rgb;
    float total = 1.0;
    for (int i = 0; i < aperture.length(); i++) {
        ivec2 sample_at = clamp(p + ivec2(round(aperture[i] * radius)),
                                ivec2(left, 0), ivec2(right, size.y - 1));
        vec4 sample_color = imageLoad(source, sample_at);
        // Reject distant foreground colors and preserve the silhouette of the sharp subject.
        float nearer = 1.0 - smoothstep(0.35, 1.1, center.a - sample_color.a);
        float weight = mix(0.18, 1.0, nearer) * smoothstep(0.01, 0.26, defocus(sample_color.a));
        sum += sample_color.rgb * weight;
        total += weight;
    }
    vec3 color = mix(center.rgb, sum / total, smoothstep(0.75, 2.0, radius));
    imageStore(scene, p, vec4(color, imageLoad(scene, p).a));
}
