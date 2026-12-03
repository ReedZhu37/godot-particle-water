shader_type canvas_item;
uniform sampler2D screen_texture : hint_screen_texture, repeat_disable, filter_nearest;
uniform float pixel_size = 2.5;
void fragment() {
    vec2 block = SCREEN_PIXEL_SIZE * pixel_size;
    COLOR = textureLod(screen_texture, (floor(SCREEN_UV / block) + 0.5) * block, 0.0);
}
