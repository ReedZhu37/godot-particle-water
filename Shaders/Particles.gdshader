shader_type spatial;
// INSTANCE_CUSTOM.xyz contains speed, vertical velocity and relative density.
uniform int field_channel = -1;
uniform vec2 field_range = vec2(0.0, 6.0);
uniform sampler2D color_ramp : source_color, filter_linear, repeat_disable;
uniform float comparison_split = 1.0;
varying flat float field_value;
varying float elevation;
void vertex() {
    elevation = (MODEL_MATRIX * vec4(VERTEX, 1.0)).y;
    field_value = INSTANCE_CUSTOM[clamp(field_channel, 0, 2)];
}
void fragment() {
    if (comparison_split < 1.0 && SCREEN_UV.x >= comparison_split) discard;
    if (field_channel >= 0) {
        float t = clamp((field_value - field_range.x) / (field_range.y - field_range.x), 0.0, 1.0);
        vec3 color = texture(color_ramp, vec2(t, 0.5)).rgb;
        // A soft rim separates overlapping spheres while keeping the scale readable in shadow.
        EMISSION = color * mix(0.64, 1.0, max(dot(normalize(NORMAL), VIEW), 0.0));
        ALBEDO = vec3(0.0);
        SPECULAR = 0.0;
    } else {
        float height = clamp(elevation / 3.4, 0.0, 1.0);
        ALBEDO = mix(vec3(0.012,0.25,0.40), vec3(0.10,0.64,0.71), height);
        ROUGHNESS = 0.42;
        METALLIC = 0.18;
        SPECULAR = 0.6;
    }
}
