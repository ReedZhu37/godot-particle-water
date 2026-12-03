shader_type spatial;
render_mode unshaded, depth_test_disabled, depth_draw_never, shadows_disabled;
uniform sampler2D scene_depth : hint_depth_texture, repeat_disable, filter_nearest;
uniform float comparison_split = 1.0;
void fragment(){
    if (SCREEN_UV.x >= comparison_split) discard;
    vec2 edge = min(UV,1.0-UV);
    float border = min(edge.x,edge.y);
    if (border > 0.026 || FRAGCOORD.z + 0.000001 >= texture(scene_depth,SCREEN_UV).r) discard;
    float along = edge.x < edge.y ? UV.y : UV.x;
    if (fract(along*9.0) > 0.62) discard;
    ALBEDO = vec3(0.84,0.94,0.98);
    ALPHA = 0.82*(1.0-smoothstep(0.013,0.026,border));
}
