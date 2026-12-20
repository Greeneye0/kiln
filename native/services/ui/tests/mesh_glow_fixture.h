// SPDX-License-Identifier: MIT
// G-buffer variants shared by the mesh glow and combined graphics pipeline tests.
#pragma once
#include <bit>
#include <cstdint>
#include <vector>

namespace mesh_glow_fixture {
constexpr uint32_t inst(uint32_t wc, uint32_t op) { return (wc << 16) | op; }
constexpr uint32_t pack4(char a, char b, char c, char d) {
    return uint32_t(uint8_t(a)) | uint32_t(uint8_t(b)) << 8 | uint32_t(uint8_t(c)) << 16 | uint32_t(uint8_t(d)) << 24;
}
inline uint32_t fbits(float v) { return std::bit_cast<uint32_t>(v); }

// Minimal valid G-buffer candidate SPIR-V with configurable member3/4 offsets and optional extra constant to vary key hash.
inline std::vector<uint32_t> build_gbuffer_spv(uint32_t m3_off = 40, uint32_t m4_off = 44, uint32_t salt = 0) {
    enum : uint32_t {
        id_glsl = 1, id_main = 2, id_void = 3, id_fn_t = 4, id_bool = 5, id_u32 = 6, id_i32 = 7, id_f32 = 8,
        id_v3f = 9, id_v4f = 10, id_inst_st = 11, id_inst_copy_st = 12, id_inst_rarr = 13, id_inst_buf_st = 14,
        id_ptr_sb_buf = 15, id_ptr_sb_inst = 16, id_var_insts = 17, id_ubo_st = 18, id_ptr_ubo = 19,
        id_ptr_ubo_f32 = 20, id_var_ubo = 21, id_ptr_out_v4 = 22, id_out3 = 23, id_out5 = 24, id_ptr_in_v3 = 25,
        id_in_view = 26, id_in_norm = 27, id_cu0 = 28, id_cu8 = 29, id_cu255 = 30, id_ci0 = 31, id_ci1 = 32,
        id_cf0 = 33, id_cf1 = 34, id_cv3_0 = 35, id_cv3_1 = 36, id_lbl_entry = 37, id_v_view = 38, id_v_norm = 39,
        id_ac_inst = 40, id_ld_inst = 41, id_cp_inst = 42, id_m3 = 43, id_m4 = 44, id_m4_shr8 = 45, id_ac_exp = 46,
        id_exp = 47, id_exp_mix = 48, id_hl_idx = 49, id_has_hl = 50, id_lbl_hl_then = 51, id_lbl_hl_merge = 52,
        id_vdir = 53, id_neg_v = 54, id_ndotv = 55, id_ac_hli = 56, id_hli = 57, id_hl_scaled = 58, id_hl_emis = 59,
        id_em_phi = 60, id_em_v4 = 61, id_salt = 62, id_bound = 63
    };
    std::vector<uint32_t> w;
    auto push = [&](std::initializer_list<uint32_t> xs) { w.insert(w.end(), xs); };
    push({0x07230203u, 0x00010500u, 0u, id_bound, 0u});
    push({inst(2, 17), 1});
    push({inst(6, 11), id_glsl, pack4('G', 'L', 'S', 'L'), pack4('.', 's', 't', 'd'), pack4('.', '4', '5', '0'), 0u});
    push({inst(3, 14), 0, 1});
    push({inst(11, 15), 4, id_main, pack4('f', 's', '_', 'm'), pack4('a', 'i', 'n', 0),
          id_out3, id_out5, id_in_view, id_in_norm, id_var_insts, id_var_ubo});
    push({inst(3, 16), id_main, 7});
    push({inst(4, 71), id_out3, 30, 3});
    push({inst(4, 71), id_out5, 30, 5});
    push({inst(4, 71), id_in_view, 30, 0});
    push({inst(4, 71), id_in_norm, 30, 1});
    push({inst(5, 72), id_inst_st, 0, 35, 0});
    push({inst(5, 72), id_inst_st, 1, 35, 32});
    push({inst(5, 72), id_inst_st, 2, 35, 36});
    push({inst(5, 72), id_inst_st, 3, 35, m3_off});
    push({inst(5, 72), id_inst_st, 4, 35, m4_off});
    push({inst(4, 71), id_inst_rarr, 6, 128});
    push({inst(5, 72), id_inst_buf_st, 0, 35, 0});
    push({inst(3, 71), id_inst_buf_st, 2});
    push({inst(4, 71), id_var_insts, 34, 0});
    push({inst(4, 71), id_var_insts, 33, 0});
    push({inst(5, 72), id_ubo_st, 0, 35, 0});
    push({inst(5, 72), id_ubo_st, 1, 35, 4});
    push({inst(3, 71), id_ubo_st, 2});
    push({inst(4, 71), id_var_ubo, 34, 0});
    push({inst(4, 71), id_var_ubo, 33, 1});
    push({inst(2, 19), id_void});
    push({inst(3, 33), id_fn_t, id_void});
    push({inst(2, 20), id_bool});
    push({inst(4, 21), id_u32, 32, 0});
    push({inst(4, 21), id_i32, 32, 1});
    push({inst(3, 22), id_f32, 32});
    push({inst(4, 23), id_v3f, id_f32, 3});
    push({inst(4, 23), id_v4f, id_f32, 4});
    push({inst(7, 30), id_inst_st, id_u32, id_u32, id_u32, id_u32, id_u32});
    push({inst(7, 30), id_inst_copy_st, id_u32, id_u32, id_u32, id_u32, id_u32});
    push({inst(3, 29), id_inst_rarr, id_inst_st});
    push({inst(3, 30), id_inst_buf_st, id_inst_rarr});
    push({inst(4, 32), id_ptr_sb_buf, 12, id_inst_buf_st});
    push({inst(4, 32), id_ptr_sb_inst, 12, id_inst_st});
    push({inst(4, 59), id_ptr_sb_buf, id_var_insts, 12});
    push({inst(4, 30), id_ubo_st, id_f32, id_f32});
    push({inst(4, 32), id_ptr_ubo, 2, id_ubo_st});
    push({inst(4, 32), id_ptr_ubo_f32, 2, id_f32});
    push({inst(4, 59), id_ptr_ubo, id_var_ubo, 2});
    push({inst(4, 32), id_ptr_out_v4, 3, id_v4f});
    push({inst(4, 59), id_ptr_out_v4, id_out3, 3});
    push({inst(4, 59), id_ptr_out_v4, id_out5, 3});
    push({inst(4, 32), id_ptr_in_v3, 1, id_v3f});
    push({inst(4, 59), id_ptr_in_v3, id_in_view, 1});
    push({inst(4, 59), id_ptr_in_v3, id_in_norm, 1});
    push({inst(4, 43), id_u32, id_cu0, 0u});
    push({inst(4, 43), id_u32, id_cu8, 8u});
    push({inst(4, 43), id_u32, id_cu255, 255u});
    push({inst(4, 43), id_i32, id_ci0, 0u});
    push({inst(4, 43), id_i32, id_ci1, 1u});
    push({inst(4, 43), id_f32, id_cf0, fbits(0.0f)});
    push({inst(4, 43), id_f32, id_cf1, fbits(1.0f)});
    push({inst(6, 44), id_v3f, id_cv3_0, id_cf0, id_cf0, id_cf0});
    push({inst(6, 44), id_v3f, id_cv3_1, id_cf1, id_cf1, id_cf1});
    if (salt) push({inst(4, 43), id_u32, id_salt, salt});
    push({inst(5, 54), id_void, id_main, 0, id_fn_t});
    push({inst(2, 248), id_lbl_entry});
    push({inst(4, 61), id_v3f, id_v_view, id_in_view});
    push({inst(4, 61), id_v3f, id_v_norm, id_in_norm});
    push({inst(6, 65), id_ptr_sb_inst, id_ac_inst, id_var_insts, id_ci0, id_cu0});
    push({inst(4, 61), id_inst_st, id_ld_inst, id_ac_inst});
    push({inst(4, 400), id_inst_copy_st, id_cp_inst, id_ld_inst});
    push({inst(5, 81), id_u32, id_m3, id_cp_inst, 3});
    push({inst(5, 81), id_u32, id_m4, id_cp_inst, 4});
    push({inst(5, 194), id_u32, id_m4_shr8, id_m4, id_cu8});
    push({inst(5, 65), id_ptr_ubo_f32, id_ac_exp, id_var_ubo, id_ci0});
    push({inst(4, 61), id_f32, id_exp, id_ac_exp});
    push({inst(8, 12), id_f32, id_exp_mix, id_glsl, 46, id_cf1, id_exp, id_cf0});
    push({inst(5, 199), id_u32, id_hl_idx, id_m3, id_cu255});
    push({inst(5, 171), id_bool, id_has_hl, id_hl_idx, id_cu0});
    push({inst(3, 247), id_lbl_hl_merge, 0});
    push({inst(4, 250), id_has_hl, id_lbl_hl_then, id_lbl_hl_merge});
    push({inst(2, 248), id_lbl_hl_then});
    push({inst(6, 12), id_v3f, id_vdir, id_glsl, 69, id_v_view});
    push({inst(4, 127), id_v3f, id_neg_v, id_vdir});
    push({inst(5, 148), id_f32, id_ndotv, id_v_norm, id_neg_v});
    push({inst(5, 65), id_ptr_ubo_f32, id_ac_hli, id_var_ubo, id_ci1});
    push({inst(4, 61), id_f32, id_hli, id_ac_hli});
    push({inst(5, 142), id_v3f, id_hl_scaled, id_cv3_1, id_hli});
    push({inst(5, 129), id_v3f, id_hl_emis, id_cv3_0, id_hl_scaled});
    push({inst(2, 249), id_lbl_hl_merge});
    push({inst(2, 248), id_lbl_hl_merge});
    push({inst(7, 245), id_v3f, id_em_phi, id_cv3_0, id_lbl_entry, id_hl_emis, id_lbl_hl_then});
    push({inst(5, 80), id_v4f, id_em_v4, id_em_phi, id_cf1});
    push({inst(3, 62), id_out3, id_em_v4});
    push({inst(3, 62), id_out5, id_em_v4});
    push({inst(1, 253)});
    push({inst(1, 56)});
    return w;
}
}  // namespace mesh_glow_fixture
