shader_type sky;

uniform sampler2D panorama : source_color, filter_linear, repeat_enable;
uniform vec4 distant_sea : source_color = vec4(0.36, 0.69, 0.84, 1.0);
uniform vec4 shallow_sea : source_color = vec4(0.39, 0.81, 0.77, 1.0);
uniform vec4 foam_color : source_color = vec4(0.93, 0.99, 0.96, 1.0);
uniform vec4 wet_sand : source_color = vec4(0.87, 0.73, 0.57, 1.0);
uniform vec4 dry_sand : source_color = vec4(0.98, 0.89, 0.73, 1.0);

void sky() {
    vec2 uv = SKY_COORDS;
    if (!AT_CUBEMAP_PASS) {
        // Lift the view in projection space so the sea horizon stays straight.
        float aspect = abs(dFdy(SCREEN_UV.y) / dFdx(SCREEN_UV.x));
        vec2 plane = (SCREEN_UV * 2.0 - 1.0) * vec2(aspect, 1.0) * 0.57735; // 60° sky FOV.
        float lift = 0.31 * inversesqrt(1.0 + dot(plane, plane));
        float pole_fade = 1.0 - smoothstep(0.25, 0.5, abs(uv.y - 0.5));
        uv.y = acos(clamp(EYEDIR.y + lift * pole_fade, -1.0, 1.0)) / PI;
    }
    float below_horizon = uv.y - 0.499;
    vec3 sky_color = texture(panorama, vec2(uv.x, min(uv.y, 0.499))).rgb;

    // Integer harmonics keep the coastline and every wave continuous across the panorama seam.
    float azimuth = uv.x * TAU;
    float shore = 0.059 + 0.018 * sin(3.0 * azimuth + 0.6) + 0.006 * sin(7.0 * azimuth + 1.2);
    float inland = below_horizon - shore;
    float sea_depth = clamp(below_horizon / shore, 0.0, 1.0);
    vec3 sea = mix(distant_sea.rgb, shallow_sea.rgb, smoothstep(0.18, 0.95, sea_depth));

    float ripple = sin(260.0 * inland + 2.0 * sin(15.0 * azimuth) + 0.7 * sin(31.0 * azimuth + 0.5));
    float broken_wave = smoothstep(0.82, 0.99, ripple) * smoothstep(-0.5, 0.8, sin(11.0 * azimuth + 155.0 * inland));
    sea = mix(sea, foam_color.rgb, broken_wave * smoothstep(0.2, 0.9, sea_depth) * 0.42);

    vec3 sand = mix(wet_sand.rgb, dry_sand.rgb, smoothstep(0.001, 0.037, inland));
    float sand_strokes = sin(60.0 * inland + 1.7 * sin(6.0 * azimuth) + sin(9.0 * azimuth + 90.0 * inland));
    sand = mix(sand, wet_sand.rgb, smoothstep(0.44, 0.98, sand_strokes) * smoothstep(0.02, 0.09, inland)
        * (1.0 - smoothstep(0.18, 0.40, inland)) * 0.18);

    float foam_edge = inland + 0.0008 * sin(47.0 * azimuth + sin(13.0 * azimuth));
    float foam_width = 0.0023 + 0.0007 * sin(21.0 * azimuth);
    float foam = smoothstep(-foam_width, -0.0007, foam_edge) * (1.0 - smoothstep(0.0, 0.0016, foam_edge));
    vec3 coast = mix(sea, sand, smoothstep(-0.0008, 0.0016, inland));
    coast = mix(coast, foam_color.rgb, foam * 0.92);
    COLOR = mix(sky_color, coast, smoothstep(-0.0005, 0.004, below_horizon));
}
