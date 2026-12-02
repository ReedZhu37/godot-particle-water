shader_type spatial;
render_mode cull_back;
varying vec2 world_xz;
void vertex() {
    world_xz = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xz;
}
void fragment() {
    vec2 units = world_xz / 0.4;
    vec2 lines = abs(fract(units + 0.5) - 0.5) / max(fwidth(units), vec2(0.0001));
    float grid = 1.0 - smoothstep(0.0, 1.15, min(lines.x, lines.y));
    ALBEDO = mix(vec3(0.019, 0.043, 0.055), vec3(0.067, 0.125, 0.145), grid);
    ROUGHNESS = 0.78;
}
