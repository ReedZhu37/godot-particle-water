shader_type sky;

uniform sampler2D panorama : source_color, filter_linear, repeat_enable;

void sky() {
    vec2 uv = SKY_COORDS;
    // Show more sky from the downward-looking camera without tilting the panorama as it orbits.
    uv.y -= 0.095 * sin(PI * uv.y);
    COLOR = texture(panorama, uv).rgb;
}
