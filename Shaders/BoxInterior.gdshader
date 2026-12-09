shader_type spatial;
render_mode cull_front, diffuse_lambert, specular_disabled;

uniform vec4 wall_color : source_color = vec4(0.680, 0.683, 0.687, 1.0);
uniform vec4 floor_color : source_color = vec4(0.710, 0.711, 0.715, 1.0);
uniform vec4 ceiling_color : source_color = vec4(0.732, 0.734, 0.735, 1.0);

varying vec3 box_position;
varying vec3 box_normal;

void vertex() {
    box_position = VERTEX;
    box_normal = NORMAL;
}

void fragment() {
    // We see the inside of the mesh. The room must receive light on that side.
    NORMAL = faceforward(NORMAL, -VIEW, NORMAL);
    ROUGHNESS = 1.0;
    // Exclude the face's normal axis when measuring distance to its nearest edge.
    vec3 edge_distance = 1.0 - abs(box_position) + abs(box_normal);
    float edge = min(edge_distance.x, min(edge_distance.y, edge_distance.z));
    float corner_light = mix(0.94, 1.0, smoothstep(0.0, 0.43, edge));

    float height = 0.5 + 0.5 * box_position.y;
    vec3 wall = wall_color.rgb * (0.90 + 0.075 * height + 0.025 * abs(box_normal.z));
    vec2 floor_position = box_position.xz;
    float floor_light = 0.94 + 0.06 * exp(-2.8 * dot(floor_position, floor_position));
    vec3 horizontal = mix(floor_color.rgb * floor_light, ceiling_color.rgb, step(0.0, box_normal.y));
    ALBEDO = mix(wall, horizontal, abs(box_normal.y)) * corner_light;
}
