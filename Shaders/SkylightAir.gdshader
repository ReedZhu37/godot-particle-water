shader_type fog;

uniform sampler2D aperture_mask : hint_default_black, filter_linear, repeat_disable;
uniform float spot_angle_degrees : hint_range(1.0, 80.0, 0.1) = 16.0;
uniform float dust_density : hint_range(0.0, 0.12, 0.001) = 0.035;

void fog() {
    // The light sits at the center of the box's +Z face and shines along -Z.
    float depth = (1.0 - UVW.z) * SIZE.z;
    float half_width = max(depth * tan(radians(spot_angle_degrees)), 0.001);
    vec2 local_xy = (UVW.xy - vec2(0.5)) * SIZE.xy;
    vec2 projected = local_xy * vec2(1.0, -1.0) / half_width;
    float radius = length(projected);
    DENSITY = 0.0;

    if (radius < 1.0) {
        vec4 aperture = textureLod(aperture_mask, projected * 0.5 + vec2(0.5), 0.0);
        float transmission = aperture.r * aperture.a;
        float rim = 1.0 - smoothstep(0.91, 1.0, radius);
        float ends = smoothstep(0.015, 0.08, depth / SIZE.z)
                * (1.0 - smoothstep(0.86, 1.0, depth / SIZE.z));
        // Low-frequency variation stays stable as the camera passes through the shaft.
        float drift = sin(dot(WORLD_POSITION, vec3(0.88, 0.63, -0.40)) + TIME * 0.12)
                * sin(dot(WORLD_POSITION, vec3(-0.39, 0.24, 0.76)) - TIME * 0.09);
        DENSITY = dust_density * transmission * rim * ends * (0.94 + 0.06 * drift);
    }

    // The actual spotlight and its shadows supply the light and its warm color.
    ALBEDO = vec3(1.0, 0.97, 0.92);
}
