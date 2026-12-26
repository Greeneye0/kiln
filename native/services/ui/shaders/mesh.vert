// SPDX-License-Identifier: MIT
#version 450
layout(location = 0) in vec4 clip;
layout(location = 1) in vec2 uv;
layout(location = 2) in vec4 tint;
layout(location = 0) out vec2 st;
layout(location = 1) out vec4 colour;
void main() {
    gl_Position = clip;
    st = uv;
    colour = tint;
}
