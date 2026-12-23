// SPDX-License-Identifier: MIT
// A hook module of hook ABI 1 (test_mod_module.py, OlderModules): every member of that ABI's KilnContext reaches something that is drawn,
// so a member that arrives wrong changes the picture. probe.spv and probe.linked-33.27.spv beside this file were built from it by
// 33.27's kiln-vfxcook (shader build --linked); they stay as they are.
#include "kiln_hooks.hlsl"

void probe_update(inout KilnSprite s, KilnContext c)
{
    s.aux += c.dt + c.t + (float)(c.time & 1023u) + (float)(c.params & 1023u);
    s.velocity += (c.wind * 3.0f + c.sun * 5.0f) * c.dt;
    s.position += kiln_rotate(c.rotation, c.user0.xyz) * c.scale * c.dt;
}
void probe_draw(inout KilnLook l, KilnSprite s, KilnContext c)
{
    l.color = c.play.tint * (1.0f + c.play.brightness) + c.origin * 0.01f + c.user1.xyz;
    l.alpha = saturate(0.5f * c.play.alpha + 0.01f * c.user0.w + 0.01f * c.user1.w);
    l.scale *= 1.0f + 0.1f * c.play.size + 0.01f * c.play.speed + 0.001f * c.play.count + 0.0001f * s.aux;
}

#define KILN_UPDATE probe_update
#define KILN_DRAW probe_draw
#include "kiln_hooks_main.hlsl"
