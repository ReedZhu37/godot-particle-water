shader_type spatial;
varying float elevation;
void vertex() {
    elevation = (MODEL_MATRIX * vec4(VERTEX, 1.0)).y;
}
void fragment() {
    float height = clamp(elevation / 3.4, 0.0, 1.0);
    ALBEDO = mix(vec3(0.012,0.25,0.40), vec3(0.10,0.64,0.71), height);
    ROUGHNESS = 0.42;
    METALLIC = 0.18;
    SPECULAR = 0.6;
}
