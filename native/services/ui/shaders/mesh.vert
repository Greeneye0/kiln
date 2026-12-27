// SPDX-License-Identifier: MIT
#version 450
layout(location = 0) in vec4 clip;
layout(location = 1) in vec2 uv;
layout(location = 2) in vec4 tint;
layout(location = 0) out vec2 st;
layout(location = 1) out vec4 colour;
#ifdef MATERIAL
layout(location = 3) in vec4 parameters;
layout(location = 4) in vec4 frame;
layout(location = 2) flat out vec4 args;
layout(location = 3) flat out vec4 view;
layout(constant_id=0) const uint op0=0;
layout(constant_id=1) const uint op1=0;
layout(constant_id=2) const uint op2=0;
layout(constant_id=3) const uint op3=0;
vec2 applyUV(vec2 v, uint op) {
    if (op==1) return v+parameters.xy;
    if (op==2) return v*parameters.zw;
    if (op==3) return v.yx;
    if (op==4) return vec2(1-v.x,v.y);
    if (op==5) return vec2(v.x,1-v.y);
    if (op==6) return vec2(1-v.y,v.x);
    return v;
}
#endif
void main() {
    gl_Position = clip;
    st = uv;
    colour = tint;
#ifdef MATERIAL
    args=parameters;
    view=frame;
    vec2 v=applyUV(applyUV(applyUV(applyUV(uv,op0),op1),op2),op3);
    st=any(isnan(v)) || any(isinf(v)) ? vec2(0) : v;
#endif
}
