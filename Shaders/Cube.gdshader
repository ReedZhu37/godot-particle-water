shader_type spatial;
varying flat int material_kind;
varying vec3 local_position;
void vertex() {
    local_position = VERTEX;
    material_kind = int(INSTANCE_CUSTOM.w + 0.5);
}

float grain_noise(vec3 cell) {
    return fract(sin(dot(cell,vec3(12.9898,78.233,37.719)))*4375.5453);
}
void fragment() {
    vec3 p = local_position;
    vec2 edge = min(UV,1.0-UV);
    float rim = 1.0-smoothstep(0.009,0.023,min(edge.x,edge.y));
    if (material_kind == 0) {
        vec3 cell = floor(p*38.0 + 0.5);
        float bead = smoothstep(0.2,0.75,length(fract(p*38.0+0.5)-0.5));
        ALBEDO = mix(vec3(0.68,0.83,0.68),vec3(0.93,0.96,0.81),0.25+0.45*grain_noise(cell)+0.25*bead);
        ROUGHNESS = 0.90;
    } else if (material_kind == 1) {
        float radial = length(vec2(p.y+0.55,p.z+0.07));
        float rings = sin(radial*128.0 + 2.2*sin(4.0*p.x+8.0*p.z)+0.8*sin(p.x*14.0));
        float grain = smoothstep(0.25,0.96,rings);
        ALBEDO = mix(vec3(0.65,0.32,0.112),vec3(0.31,0.123,0.038),grain*0.69);
        ROUGHNESS = 0.61;
    } else {
        float brush = sin(292.0*(UV.y+0.005*sin(UV.x*18.0)));
        ALBEDO = mix(vec3(0.225,0.295,0.355)*(1.0+0.06*brush),vec3(0.69,0.76,0.79),rim);
        METALLIC = 0.58;
        ROUGHNESS = 0.32 + 0.035*brush;
    }
}
