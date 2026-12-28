// SPDX-License-Identifier: MIT
// A hand-built fragment shader shaped like the game's model G-buffer shaders, for the overlay linker's tests and the
// shader swap's. It holds the glow patch's highlight site too (mesh_glow_patch.h), so the same module takes both.
// Nothing here is taken from the game; Opts breaks one rule of the linker at a time.
#pragma once
#include <bit>
#include <cstdint>
#include <cstring>
#include <vector>

namespace overlay_fixture {

struct Opts {
    uint32_t version = 0x00010500;
    bool sampled_nonuniform_cap = true;
    bool fs_main = true;
    uint32_t bindless_length = 32768;
    bool bindless_3d = false;
    bool second_sampler = false;
    bool second_bindless = false;       // the bindless array declared twice, as the game does
    bool sampler_listed = true;
    uint32_t stride = 128;
    bool tint_four = false;             // uint[4] at 96
    bool second_load = false;           // the instance is loaded twice
    bool tint_alpha_read = false;       // tint word >> 24
    bool tint_whole_use = false;        // the tint word is added to itself
    bool tint_composite_rgb = false;    // read from the loaded struct, RGB only: still links
    bool tint_composite_alpha = false;  // read from the loaded struct, alpha bits
    bool instance_stored = false;       // the whole struct is stored into a local
    bool wet_vec2 = false;              // the last input isn't a float
    bool second_position_load = false;
    bool late_position = false;         // the position is loaded in one branch only
    bool double_store = false;
    bool store_gap = false;
    bool discard = false;
    bool early_return = false;
    bool five_outputs = false;
    uint32_t salt = 0;                  // another constant: another module
};

inline std::vector<uint32_t> build(const Opts& o = {}) {
    std::vector<uint32_t> w{0x07230203u, o.version, 0u, 0u, 0u};
    uint32_t next = 1;
    auto id = [&] { return next++; };
    auto op = [&](uint32_t code, const std::vector<uint32_t>& args) {
        w.push_back(uint32_t(args.size() + 1) << 16 | code);
        w.insert(w.end(), args.begin(), args.end());
    };
    auto text = [](const char* s) {
        std::vector<uint32_t> out(std::strlen(s) / 4 + 1, 0u);
        std::memcpy(out.data(), s, std::strlen(s));
        return out;
    };

    const uint32_t glsl = id(), main = id();
    const uint32_t t_void = id(), t_fn = id(), t_bool = id(), t_u32 = id(), t_i32 = id(), t_f32 = id(), t_v2 = id(),
                   t_v3 = id(), t_v4 = id(), t_uv4 = id();
    const uint32_t t_image = id(), c_length = id(), t_images = id(), p_images = id(), bindless = id();
    const uint32_t t_sampler = id(), p_sampler = id(), sampler = id(), sampler2 = id(), bindless2 = id();
    const uint32_t c_tints = id(), t_tints = id(), t_tints_fn = id(), t_inst = id(), t_copy = id(), t_rarr = id(),
                   t_buf = id(), p_buf = id(), p_inst = id(), p_u32 = id(), insts = id(), p_local = id();
    const uint32_t t_ubo = id(), p_ubo = id(), p_ubo_f = id(), ubo = id();
    const uint32_t p_out_v4 = id(), p_out_uv4 = id(), p_out_u32 = id();
    const uint32_t out0 = id(), out1 = id(), out2 = id(), out3 = id(), out4 = id(), out5 = id();
    const uint32_t p_in_v4 = id(), p_in_v3 = id(), p_in_v2 = id(), p_in_f = id();
    const uint32_t in_view = id(), in_normal = id(), in_bind = id(), in_normal2 = id(), in_extra = id(), in_wet = id();
    const uint32_t u0 = id(), u1 = id(), u8 = id(), u16 = id(), u24 = id(), u255 = id(), u_top = id(), u_salt = id();
    const uint32_t i0 = id(), i1 = id(), i7 = id(), f0 = id(), f1 = id(), v3_0 = id(), v3_1 = id(), uv4_0 = id();

    op(17, {1});  // Shader
    op(17, {5301});
    if (o.sampled_nonuniform_cap) op(17, {5307});
    {
        std::vector<uint32_t> a{glsl};
        const auto name = text("GLSL.std.450");
        a.insert(a.end(), name.begin(), name.end());
        op(11, a);
    }
    op(14, {0, 1});
    {
        std::vector<uint32_t> a{4, main};
        const auto name = text(o.fs_main ? "fs_main" : "main");
        a.insert(a.end(), name.begin(), name.end());
        for (uint32_t v : {out0, out1, out2, out3, out4, in_view, in_normal, in_bind, in_normal2, in_extra, in_wet,
                           insts, ubo, bindless})
            a.push_back(v);
        if (!o.five_outputs) a.push_back(out5);
        if (o.sampler_listed) a.push_back(sampler);
        if (o.second_sampler) a.push_back(sampler2);
        if (o.second_bindless) a.push_back(bindless2);
        op(15, a);
    }
    op(16, {main, 7});  // OriginUpperLeft

    const uint32_t outs[6] = {out0, out1, out2, out3, out4, out5};
    for (uint32_t k = 0; k < (o.five_outputs ? 5u : 6u); ++k) op(71, {outs[k], 30, k});
    op(71, {in_view, 30, 0});
    op(71, {in_normal, 30, 1});
    op(71, {in_bind, 30, 10});
    op(71, {in_normal2, 30, 11});
    op(71, {in_extra, 30, 12});
    op(71, {in_wet, 30, 13});
    // offsets 0, 32, 36, 40 (highlight), 44 (flags), 48, 80, 96 (tints), 108, 124
    const uint32_t offsets[10] = {0, 32, 36, 40, 44, 48, 80, 96, 108, 124};
    for (uint32_t k = 0; k < 10; ++k) op(72, {t_inst, k, 35, offsets[k]});
    op(71, {t_tints, 6, 4});
    op(71, {t_rarr, 6, o.stride});
    op(72, {t_buf, 0, 35, 0});
    op(71, {t_buf, 2});
    op(71, {insts, 34, 0});
    op(71, {insts, 33, 0});
    op(72, {t_ubo, 0, 35, 0});
    op(72, {t_ubo, 1, 35, 4});
    op(71, {t_ubo, 2});
    op(71, {ubo, 34, 0});
    op(71, {ubo, 33, 1});
    op(71, {bindless, 34, 4});
    op(71, {bindless, 33, 0});
    if (o.second_bindless) {
        op(71, {bindless2, 34, 4});
        op(71, {bindless2, 33, 0});
    }
    op(71, {sampler, 34, 2});
    op(71, {sampler, 33, 16});
    if (o.second_sampler) {
        op(71, {sampler2, 34, 2});
        op(71, {sampler2, 33, 17});
    }

    op(19, {t_void});
    op(33, {t_fn, t_void});
    op(20, {t_bool});
    op(21, {t_u32, 32, 0});
    op(21, {t_i32, 32, 1});
    op(22, {t_f32, 32});
    op(23, {t_v2, t_f32, 2});
    op(23, {t_v3, t_f32, 3});
    op(23, {t_v4, t_f32, 4});
    op(23, {t_uv4, t_u32, 4});
    op(25, {t_image, t_f32, o.bindless_3d ? 2u : 1u, 2, 0, 0, 1, 0});
    op(43, {t_u32, c_length, o.bindless_length});
    op(28, {t_images, t_image, c_length});
    op(32, {p_images, 0, t_images});
    op(59, {p_images, bindless, 0});
    if (o.second_bindless) op(59, {p_images, bindless2, 0});
    op(26, {t_sampler});
    op(32, {p_sampler, 0, t_sampler});
    op(59, {p_sampler, sampler, 0});
    if (o.second_sampler) op(59, {p_sampler, sampler2, 0});
    op(43, {t_u32, c_tints, o.tint_four ? 4u : 3u});
    op(28, {t_tints, t_u32, c_tints});
    op(28, {t_tints_fn, t_u32, c_tints});
    op(30, {t_inst, t_u32, t_u32, t_u32, t_u32, t_u32, t_v4, t_u32, t_tints, t_u32, t_u32});
    op(30, {t_copy, t_u32, t_u32, t_u32, t_u32, t_u32, t_v4, t_u32, t_tints_fn, t_u32, t_u32});
    op(29, {t_rarr, t_inst});
    op(30, {t_buf, t_rarr});
    op(32, {p_buf, 12, t_buf});
    op(32, {p_inst, 12, t_inst});
    op(32, {p_u32, 12, t_u32});
    op(59, {p_buf, insts, 12});
    op(32, {p_local, 7, t_copy});
    op(30, {t_ubo, t_f32, t_f32});
    op(32, {p_ubo, 2, t_ubo});
    op(32, {p_ubo_f, 2, t_f32});
    op(59, {p_ubo, ubo, 2});
    op(32, {p_out_v4, 3, t_v4});
    op(32, {p_out_uv4, 3, t_uv4});
    op(32, {p_out_u32, 3, t_u32});
    for (uint32_t k = 0; k < (o.five_outputs ? 5u : 6u); ++k)
        op(59, {k == 2 ? p_out_uv4 : k == 3 ? p_out_u32 : p_out_v4, outs[k], 3});
    op(32, {p_in_v4, 1, t_v4});
    op(32, {p_in_v3, 1, t_v3});
    op(32, {p_in_v2, 1, t_v2});
    op(32, {p_in_f, 1, t_f32});
    op(59, {p_in_v3, in_view, 1});
    op(59, {p_in_v3, in_normal, 1});
    op(59, {p_in_v4, in_bind, 1});
    op(59, {p_in_v2, in_normal2, 1});
    op(59, {p_in_v3, in_extra, 1});
    op(59, {o.wet_vec2 ? p_in_v2 : p_in_f, in_wet, 1});
    op(43, {t_u32, u0, 0});
    op(43, {t_u32, u1, 1});
    op(43, {t_u32, u8, 8});
    op(43, {t_u32, u16, 16});
    op(43, {t_u32, u24, 24});
    op(43, {t_u32, u255, 255});
    op(43, {t_u32, u_top, 0xFF000000u});
    op(43, {t_i32, i0, 0});
    op(43, {t_i32, i1, 1});
    op(43, {t_i32, i7, 7});
    op(43, {t_f32, f0, std::bit_cast<uint32_t>(0.0f)});
    op(43, {t_f32, f1, std::bit_cast<uint32_t>(1.0f)});
    op(44, {t_v3, v3_0, f0, f0, f0});
    op(44, {t_v3, v3_1, f1, f1, f1});
    op(44, {t_uv4, uv4_0, u0, u0, u0, u0});
    if (o.salt) op(43, {t_u32, u_salt, o.salt});

    const uint32_t entry = id(), then = id(), merge = id(), side = id(), rest = id();
    const uint32_t local = id(), view = id(), normal = id(), normal2 = id(), bind = id(), bind2 = id();
    const uint32_t ac = id(), loaded = id(), ac2 = id(), loaded2 = id(), copy = id(), m3 = id(), m4 = id(), m4s = id();
    const uint32_t tp = id(), tint = id(), tr = id(), ts = id(), tg = id(), extra = id();
    const uint32_t x1 = id(), x2 = id(), x3 = id();
    const uint32_t ace = id(), exposure = id(), mix = id(), hl = id(), has = id();
    const uint32_t vdir = id(), neg = id(), ndotv = id(), ach = id(), hli = id(), scaled = id(), emis = id();
    const uint32_t emphi = id(), emv4 = id(), o1 = id(), gap = id();

    op(54, {t_void, main, 0, t_fn});
    op(248, {entry});
    if (o.instance_stored) op(59, {p_local, local, 7});
    op(61, {t_v3, view, in_view});
    op(61, {t_v3, normal, in_normal});
    op(61, {t_v2, normal2, in_normal2});
    if (!o.late_position) op(61, {t_v4, bind, in_bind});
    if (o.second_position_load) op(61, {t_v4, bind2, in_bind});
    op(65, {p_inst, ac, insts, i0, u0});
    op(61, {t_inst, loaded, ac});
    if (o.second_load) {
        op(65, {p_inst, ac2, insts, i0, u1});
        op(61, {t_inst, loaded2, ac2});
    }
    op(400, {t_copy, copy, loaded});
    op(81, {t_u32, m3, copy, 3});
    op(81, {t_u32, m4, copy, 4});
    op(194, {t_u32, m4s, m4, u8});
    op(65, {p_u32, tp, insts, i0, u0, i7, u0});
    op(61, {t_u32, tint, tp});
    op(199, {t_u32, tr, tint, u255});
    op(194, {t_u32, ts, tint, u8});
    op(199, {t_u32, tg, ts, u255});
    if (o.tint_alpha_read) {
        op(194, {t_u32, extra, tint, u24});
        op(128, {t_u32, id(), extra, u0});  // and used: an unread shift reads nothing
    }
    if (o.tint_whole_use) op(128, {t_u32, extra, tint, tint});
    if (o.tint_composite_rgb) {
        op(81, {t_u32, x1, copy, 7, 1});
        op(194, {t_u32, x2, x1, u16});
        op(199, {t_u32, x3, x2, u255});
    }
    if (o.tint_composite_alpha) {
        op(81, {t_u32, x1, copy, 7, 2});
        op(199, {t_u32, x2, x1, u_top});
    }
    if (o.instance_stored) op(62, {local, copy});
    op(65, {p_ubo_f, ace, ubo, i0});
    op(61, {t_f32, exposure, ace});
    op(12, {t_f32, mix, glsl, 46, f1, exposure, f0});
    op(199, {t_u32, hl, m3, u255});
    op(171, {t_bool, has, hl, u0});
    op(247, {merge, 0});
    op(250, {has, then, merge});
    op(248, {then});
    if (o.late_position) op(61, {t_v4, bind, in_bind});
    op(12, {t_v3, vdir, glsl, 69, view});
    op(127, {t_v3, neg, vdir});
    op(148, {t_f32, ndotv, normal, neg});
    op(65, {p_ubo_f, ach, ubo, i1});
    op(61, {t_f32, hli, ach});
    op(142, {t_v3, scaled, v3_1, hli});
    op(129, {t_v3, emis, v3_0, scaled});
    op(249, {merge});
    op(248, {merge});
    op(245, {t_v3, emphi, v3_0, entry, emis, then});
    op(80, {t_v4, emv4, emphi, f1});
    op(80, {t_v4, o1, normal2, normal2});
    if (o.discard || o.early_return) {
        op(247, {rest, 0});
        op(250, {has, side, rest});
        op(248, {side});
        op(o.discard ? 252 : 253, {});
        op(248, {rest});
    }
    op(62, {out0, emv4});
    if (o.store_gap) op(129, {t_f32, gap, f1, f1});
    op(62, {out1, o1});
    op(62, {out2, uv4_0});
    op(62, {out3, u0});
    op(62, {out4, emv4});
    if (!o.five_outputs) op(62, {out5, emv4});
    if (o.double_store) op(62, {out5, emv4});
    op(253, {});
    op(56, {});
    w[3] = next;
    return w;
}

}  // namespace overlay_fixture
