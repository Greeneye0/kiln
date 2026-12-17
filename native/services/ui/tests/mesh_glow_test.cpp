// SPDX-License-Identifier: MIT
// Host unit tests for held-weapon mesh glow: mesh_glow_core.h + mesh_glow_patch.cpp (kiln#325).
#include <atomic>
#include <bit>
#include <cassert>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <limits>
#include <thread>
#include <vector>

#include "mesh_glow_core.h"
#include "mesh_glow_patch.h"

using namespace kui::mglow;
using namespace kui::mesh_glow;

namespace {

int g_checks = 0;
#define CHECK(cond)                                                               \
    do {                                                                          \
        ++g_checks;                                                               \
        if (!(cond)) {                                                            \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);  \
            std::abort();                                                         \
        }                                                                         \
    } while (0)

constexpr uint32_t inst(uint32_t wc, uint32_t op) { return (wc << 16) | op; }
constexpr uint32_t pack4(char a, char b, char c, char d) {
    return uint32_t(uint8_t(a)) | uint32_t(uint8_t(b)) << 8 | uint32_t(uint8_t(c)) << 16 | uint32_t(uint8_t(d)) << 24;
}
uint32_t fbits(float v) { return std::bit_cast<uint32_t>(v); }

// Builds a minimal valid SPIR-V 1.5 fragment shader mirroring Model_GBuffer_*GpuCulling2* FS, including:
// - ArrayStride 128 StorageBuffer runtime array of RenderInstanceData (members 3 @+40, 4 @+44)
// - Uniform buffer with exposure scale (FMix(1.0, exposure, _)) + highlight intensity
// - Highlight block (member3 & 255 != 0 -> Normalize(viewVec), FNegate, Dot(N, -V), FAdd(baseEm, scaled))
// - Merge block with emPhi and a downstream branch + OpPhi citing mergeLabel to verify CFG/SSA rewriting!
struct FixtureOpts {
    bool use_copy_logical = true;
    bool include_loc5_out = true;
    bool include_highlight = true;
    bool read_reserved_m3 = false;
    bool read_reserved_m4 = false;
    bool second_extract_m3_reserved = false;
    bool direct_access_chain_m4 = false;
    bool chained_access_chain_m3 = false;
    bool aliasing_m3_m4_offsets = false;
    bool loop_merge_in_merge_block = false;
    bool literal_collision_em_phi = false;
    bool opline_between_phis = false;
    bool array_length_literal_collision = false;
    uint32_t stride = 128;
};

std::vector<uint32_t> build_gbuffer_fixture(const FixtureOpts& opt = {}) {
    // IDs
    enum : uint32_t {
        id_glsl = 1,
        id_main = 2,
        id_void = 3,
        id_fn_t = 4,
        id_bool = 5,
        id_u32 = 6,
        id_i32 = 7,
        id_f32 = 8,
        id_v3f = 9,
        id_v4f = 10,
        id_inst_st = 11,
        id_inst_copy_st = 12,
        id_inst_rarr = 13,
        id_inst_buf_st = 14,
        id_ptr_sb_buf = 15,
        id_ptr_sb_inst = 16,
        id_var_insts = 17,
        id_ubo_st = 18,
        id_ptr_ubo = 19,
        id_ptr_ubo_f32 = 20,
        id_var_ubo = 21,
        id_ptr_out_v4 = 22,
        id_out3 = 23,
        id_out5 = 24,
        id_ptr_in_v3 = 25,
        id_in_view = 26,
        id_in_norm = 27,
        id_cu0 = 28,
        id_cu8 = 29,
        id_cu255 = 30,
        id_cu65535 = 31,
        id_ci0 = 32,
        id_ci1 = 33,
        id_cf0 = 34,
        id_cf1 = 35,
        id_cv3_0 = 36,
        id_cv3_1 = 37,
        id_lbl_entry = 38,
        id_v_view = 39,
        id_v_norm = 40,
        id_ac_inst = 41,
        id_ld_inst = 42,
        id_cp_inst = 43,
        id_m3 = 44,
        id_m4 = 45,
        id_m4_shr8 = 46,
        id_ac_exp = 47,
        id_exp = 48,
        id_exp_mix = 49,
        id_hl_idx = 50,
        id_has_hl = 51,
        id_lbl_hl_then = 52,
        id_lbl_hl_merge = 53,
        id_vdir = 54,
        id_neg_v = 55,
        id_ndotv = 56,
        id_ac_hli = 57,
        id_hli = 58,
        id_hl_scaled = 59,
        id_hl_emis = 60,
        id_em_phi = 61,
        id_lbl_post_then = 62,
        id_lbl_post_merge = 63,
        id_em_post_phi = 64,
        id_em_v4 = 65,
        id_res_viol = 66,
        id_m3_dup = 67,
        id_ptr_sb_u32 = 68,
        id_ci4 = 69,
        id_lbl_sw_case = 70,
        id_lbl_sw_merge = 71,
        id_ci3 = 72,
        id_dbg_file = 73,
        id_extra_phi = 74,
        id_u32_rarr = 75,
        id_arr_buf_st = 76,
        id_ptr_arr_buf = 77,
        id_var_arr_buf = 78,
        id_arr_len = 79,
        id_bound = 80
    };

    std::vector<uint32_t> w;
    auto push = [&](std::initializer_list<uint32_t> xs) { w.insert(w.end(), xs); };

    // Header (SPIR-V 1.5)
    push({0x07230203u, 0x00010500u, 0u, id_bound, 0u});
    // Capability Shader
    push({inst(2, 17), 1});
    // OpExtInstImport "GLSL.std.450"
    push({inst(6, 11), id_glsl, pack4('G', 'L', 'S', 'L'), pack4('.', 's', 't', 'd'), pack4('.', '4', '5', '0'), 0u});
    // OpMemoryModel Logical GLSL450
    push({inst(3, 14), 0, 1});
    // OpEntryPoint Fragment %main "fs_main" %out3 [%out5] %in_view %in_norm %var_insts %var_ubo [%var_arr_buf]
    // SPIR-V 1.4+ requires all statically used global OpVariables (incl. StorageBuffer/Uniform) in the interface list.
    {
        std::vector<uint32_t> ep = {4, id_main, pack4('f', 's', '_', 'm'), pack4('a', 'i', 'n', 0), id_out3};
        if (opt.include_loc5_out) ep.push_back(id_out5);
        ep.push_back(id_in_view);
        ep.push_back(id_in_norm);
        ep.push_back(id_var_insts);
        ep.push_back(id_var_ubo);
        if (opt.array_length_literal_collision) ep.push_back(id_var_arr_buf);
        w.push_back(inst(uint32_t(ep.size() + 1), 15));
        w.insert(w.end(), ep.begin(), ep.end());
    }
    // OpExecutionMode %main OriginUpperLeft
    push({inst(3, 16), id_main, 7});
    if (opt.opline_between_phis) push({inst(4, 7), id_dbg_file, pack4('g', '.', 'h', 'l'), pack4('s', 'l', 0, 0)});

    // Decorations
    push({inst(4, 71), id_out3, 30, 3});  // Location 3
    if (opt.include_loc5_out) push({inst(4, 71), id_out5, 30, 5});  // Location 5
    push({inst(4, 71), id_in_view, 30, 0});
    push({inst(4, 71), id_in_norm, 30, 1});
    // RenderInstanceData member offsets (0..4; members 3 @40, 4 @44)
    push({inst(5, 72), id_inst_st, 0, 35, 0});
    push({inst(5, 72), id_inst_st, 1, 35, 32});
    push({inst(5, 72), id_inst_st, 2, 35, 36});
    push({inst(5, 72), id_inst_st, 3, 35, 40});
    push({inst(5, 72), id_inst_st, 4, 35, opt.aliasing_m3_m4_offsets ? 40u : 44u});
    push({inst(4, 71), id_inst_rarr, 6, opt.stride});  // ArrayStride
    push({inst(5, 72), id_inst_buf_st, 0, 35, 0});
    push({inst(3, 71), id_inst_buf_st, 2});            // Block
    push({inst(4, 71), id_var_insts, 34, 0});          // DescriptorSet 0
    push({inst(4, 71), id_var_insts, 33, 0});          // Binding 0
    push({inst(5, 72), id_ubo_st, 0, 35, 0});
    push({inst(5, 72), id_ubo_st, 1, 35, 4});
    push({inst(3, 71), id_ubo_st, 2});                 // Block
    push({inst(4, 71), id_var_ubo, 34, 0});            // DescriptorSet 0
    push({inst(4, 71), id_var_ubo, 33, 1});            // Binding 1
    if (opt.array_length_literal_collision) {
        push({inst(4, 71), id_u32_rarr, 6, 4});  // ArrayStride 4
        for (uint32_t m = 0; m <= id_em_phi; ++m) push({inst(5, 72), id_arr_buf_st, m, 35, m * 4u});
        push({inst(3, 71), id_arr_buf_st, 2});   // Block
        push({inst(4, 71), id_var_arr_buf, 34, 0});
        push({inst(4, 71), id_var_arr_buf, 33, 2});
    }

    // Types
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
    if (opt.direct_access_chain_m4 || opt.chained_access_chain_m3) push({inst(4, 32), id_ptr_sb_u32, 12, id_u32});
    push({inst(4, 59), id_ptr_sb_buf, id_var_insts, 12});
    if (opt.array_length_literal_collision) {
        push({inst(3, 29), id_u32_rarr, id_u32});
        w.push_back(inst(2u + id_em_phi + 1u, 30));  // OpTypeStruct: 61 uints + member 61 (== id_em_phi) = RuntimeArray
        w.push_back(id_arr_buf_st);
        for (uint32_t m = 0; m < id_em_phi; ++m) w.push_back(id_u32);
        w.push_back(id_u32_rarr);
        push({inst(4, 32), id_ptr_arr_buf, 12, id_arr_buf_st});
        push({inst(4, 59), id_ptr_arr_buf, id_var_arr_buf, 12});
    }
    push({inst(4, 30), id_ubo_st, id_f32, id_f32});
    push({inst(4, 32), id_ptr_ubo, 2, id_ubo_st});
    push({inst(4, 32), id_ptr_ubo_f32, 2, id_f32});
    push({inst(4, 59), id_ptr_ubo, id_var_ubo, 2});
    push({inst(4, 32), id_ptr_out_v4, 3, id_v4f});
    push({inst(4, 59), id_ptr_out_v4, id_out3, 3});
    if (opt.include_loc5_out) push({inst(4, 59), id_ptr_out_v4, id_out5, 3});
    push({inst(4, 32), id_ptr_in_v3, 1, id_v3f});
    push({inst(4, 59), id_ptr_in_v3, id_in_view, 1});
    push({inst(4, 59), id_ptr_in_v3, id_in_norm, 1});

    // Constants
    push({inst(4, 43), id_u32, id_cu0, 0u});
    push({inst(4, 43), id_u32, id_cu8, 8u});
    push({inst(4, 43), id_u32, id_cu255, 255u});
    push({inst(4, 43), id_u32, id_cu65535, 65535u});
    push({inst(4, 43), id_i32, id_ci0, 0u});
    push({inst(4, 43), id_i32, id_ci1, 1u});
    if (opt.direct_access_chain_m4) push({inst(4, 43), id_i32, id_ci4, 4u});
    if (opt.chained_access_chain_m3) push({inst(4, 43), id_i32, id_ci3, 3u});
    push({inst(4, 43), id_f32, id_cf0, fbits(0.0f)});
    push({inst(4, 43), id_f32, id_cf1, fbits(1.0f)});
    push({inst(6, 44), id_v3f, id_cv3_0, id_cf0, id_cf0, id_cf0});
    push({inst(6, 44), id_v3f, id_cv3_1, id_cf1, id_cf1, id_cf1});

    // Function
    push({inst(5, 54), id_void, id_main, 0, id_fn_t});
    push({inst(2, 248), id_lbl_entry});
    push({inst(4, 61), id_v3f, id_v_view, id_in_view});
    push({inst(4, 61), id_v3f, id_v_norm, id_in_norm});
    push({inst(6, 65), id_ptr_sb_inst, id_ac_inst, id_var_insts, id_ci0, id_cu0});
    push({inst(4, 61), id_inst_st, id_ld_inst, id_ac_inst});
    uint32_t inst_val = id_ld_inst;
    if (opt.use_copy_logical) {
        push({inst(4, 400), id_inst_copy_st, id_cp_inst, id_ld_inst});
        inst_val = id_cp_inst;
    }
    push({inst(5, 81), id_u32, id_m3, inst_val, 3});
    push({inst(5, 81), id_u32, id_m4, inst_val, 4});
    push({inst(5, 194), id_u32, id_m4_shr8, id_m4, id_cu8});
    if (opt.read_reserved_m3) push({inst(5, 199), id_u32, id_res_viol, id_m3, id_cu65535});
    if (opt.read_reserved_m4) push({inst(5, 199), id_u32, id_res_viol, id_m4, id_cu255});
    if (opt.second_extract_m3_reserved) {
        push({inst(5, 81), id_u32, id_m3_dup, inst_val, 3});
        push({inst(5, 199), id_u32, id_res_viol, id_m3_dup, id_cu65535});
    }
    if (opt.direct_access_chain_m4) {
        push({inst(7, 65), id_ptr_sb_u32, id_res_viol, id_var_insts, id_ci0, id_cu0, id_ci4});
    }
    if (opt.chained_access_chain_m3) {
        // Two-step chained OpAccessChain through element pointer id_ac_inst into member 3!
        push({inst(5, 65), id_ptr_sb_u32, id_res_viol, id_ac_inst, id_ci3});
    }

    // Exposure uniform read + FMix(1.0, exposure, 0.0)
    push({inst(5, 65), id_ptr_ubo_f32, id_ac_exp, id_var_ubo, id_ci0});
    push({inst(4, 61), id_f32, id_exp, id_ac_exp});
    push({inst(8, 12), id_f32, id_exp_mix, id_glsl, 46, id_cf1, id_exp, id_cf0});

    uint32_t final_em = id_cv3_0;
    if (opt.include_highlight) {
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
        if (opt.opline_between_phis) {
            // SPIR-V 2.16.1 allows OpLine between consecutive OpPhi instructions in a block.
            push({inst(4, 8), id_dbg_file, 42u, 0u});
            push({inst(7, 245), id_f32, id_extra_phi, id_cf0, id_lbl_entry, id_hli, id_lbl_hl_then});
        }
        if (opt.loop_merge_in_merge_block) {
            push({inst(4, 246), id_lbl_post_merge, id_lbl_post_then, 0});
            push({inst(2, 249), id_lbl_post_then});
            push({inst(2, 248), id_lbl_post_then});
            push({inst(4, 250), id_has_hl, id_lbl_hl_merge, id_lbl_post_merge});
            push({inst(2, 248), id_lbl_post_merge});
            final_em = id_em_phi;
        } else {
            // Downstream branch directly inside merge_block whose target OpPhi cites id_lbl_hl_merge!
            // This explicitly tests that splitting id_lbl_hl_merge updates downstream OpPhi block predecessors!
            push({inst(3, 247), id_lbl_post_merge, 0});
            push({inst(4, 250), id_has_hl, id_lbl_post_then, id_lbl_post_merge});
            push({inst(2, 248), id_lbl_post_then});
            push({inst(2, 249), id_lbl_post_merge});
            push({inst(2, 248), id_lbl_post_merge});
            push({inst(7, 245), id_v3f, id_em_post_phi, id_em_phi, id_lbl_hl_merge, id_em_phi, id_lbl_post_then});
            if (opt.literal_collision_em_phi) {
                // OpSwitch case literal numerically equals id_em_phi (61): rewriter must NOT rewrite literal slots!
                push({inst(3, 247), id_lbl_sw_merge, 0});
                push({inst(5, 251), id_hl_idx, id_lbl_sw_merge, id_em_phi, id_lbl_sw_case});
                push({inst(2, 248), id_lbl_sw_case});
                push({inst(2, 249), id_lbl_sw_merge});
                push({inst(2, 248), id_lbl_sw_merge});
            }
            if (opt.array_length_literal_collision) {
                // OpArrayLength member-index literal equals id_em_phi (61): must NOT be rewritten to em_final!
                push({inst(5, 68), id_u32, id_arr_len, id_var_arr_buf, id_em_phi});
            }
            final_em = id_em_post_phi;
        }
    }

    push({inst(5, 80), id_v4f, id_em_v4, final_em, id_cf1});
    push({inst(3, 62), id_out3, id_em_v4});
    if (opt.include_loc5_out) push({inst(3, 62), id_out5, id_em_v4});
    push({inst(1, 253)});  // OpReturn
    push({inst(1, 56)});   // OpFunctionEnd
    return w;
}

void test_packing_and_words() {
    // RGB565 accuracy for all 5 element colours from kiln#325 + extremes
    CHECK(pack_rgb565(0x000000) == 0x0000);
    CHECK(pack_rgb565(0xFFFFFF) == 0xFFFF);
    CHECK(pack_rgb565(0xFF0000) == 0xF800);
    CHECK(pack_rgb565(0x00FF00) == 0x07E0);
    CHECK(pack_rgb565(0x0000FF) == 0x001F);

    // Fire orange (255, 110, 20)
    const uint16_t fire = pack_rgb565(0xFF6E14);
    CHECK(((fire >> 11) & 31u) == 31u);
    CHECK(((fire >> 5) & 63u) == 27u);
    CHECK((fire & 31u) == 2u);

    // 7-bit nonlinear HDR intensity encoding
    CHECK(pack_intensity7(0.0f) == 0);
    CHECK(pack_intensity7(-1.0f) == 0);
    CHECK(pack_intensity7(std::numeric_limits<float>::quiet_NaN()) == 0);
    CHECK(pack_intensity7(1e-6f) == 1);  // positive values never drop to 0
    CHECK(pack_intensity7(1.0f) == 32);
    CHECK(std::fabs(decode_intensity7(32) - 1.0f) < 0.04f);
    CHECK(pack_intensity7(4.0f) == 64);
    CHECK(pack_intensity7(16.0f) == 127);
    CHECK(pack_intensity7(99.0f) == 127);
    for (int i = 1; i < 127; ++i) CHECK(decode_intensity7(uint8_t(i)) < decode_intensity7(uint8_t(i + 1)));

    // apply_to_words preserves highlight group (m3 bits 0..7), transparency (m3 bits 24..31),
    // VS/MS flag (m4 bit 0), and emissiveFactor RGB (m4 bits 8..31)!
    uint32_t m3 = 0xAB000005u;  // transparency 0xAB, highlight Group2 (5)
    uint32_t m4 = 0xCCDDEE01u;  // emissiveFactor 0xCCDDEE, bit0 = 1
    PackedGlow pg{fire, 45};
    pg.apply_to_words(m3, m4);
    CHECK((m3 & 0x000000FFu) == 0x05u);
    CHECK((m3 & 0xFF000000u) == 0xAB000000u);
    CHECK(((m3 >> 8) & 0xFFFFu) == fire);
    CHECK((m4 & 0x00000001u) == 0x01u);
    CHECK((m4 & 0xFFFFFF00u) == 0xCCDDEE00u);
    CHECK(((m4 >> 1) & 0x7Fu) == 45u);

    // Inactive glow leaves both words untouched
    uint32_t m3_b = m3, m4_b = m4;
    PackedGlow{}.apply_to_words(m3_b, m4_b);
    CHECK(m3_b == m3 && m4_b == m4);
}

void test_pulse_and_validation() {
    // Steady
    CHECK(std::fabs(evaluate_intensity(2.5f, 0.0f, 0.4f, 123456) - 2.5f) < 1e-6f);
    // Pulsing at 1 Hz: peak at 250ms (sin(pi/2)=1 -> wave=1 -> 1.0*base), trough at 750ms (sin(3pi/2)=-1 -> wave=0 -> min_f*base)
    CHECK(std::fabs(evaluate_intensity(2.0f, 1.0f, 0.3f, 250) - 2.0f) < 1e-4f);
    CHECK(std::fabs(evaluate_intensity(2.0f, 1.0f, 0.3f, 750) - 0.6f) < 1e-4f);
    CHECK(std::fabs(evaluate_intensity(2.0f, 1.0f, 0.3f, 0) - 1.3f) < 1e-4f);

    // Validation
    KilnRenderGlow g{};
    g.size = sizeof(KilnRenderGlow);
    g.entity = 100;
    g.rgb = 0xFF6E14;
    g.intensity = 1.5f;
    g.pulse_speed = 0.5f;
    g.pulse_min_factor = 0.4f;
    CHECK(validate_glow(&g));
    CHECK(!validate_glow(nullptr));
    auto bad = g; bad.size = 16; CHECK(!validate_glow(&bad));
    bad = g; bad.entity = 0; CHECK(!validate_glow(&bad));
    bad = g; bad.rgb = 0xFF112233u; CHECK(!validate_glow(&bad));
    bad = g; bad.intensity = 0.0f; CHECK(!validate_glow(&bad));
    bad = g; bad.intensity = -1.0f; CHECK(!validate_glow(&bad));
    bad = g; bad.intensity = std::numeric_limits<float>::infinity(); CHECK(!validate_glow(&bad));
    bad = g; bad.pulse_speed = -0.1f; CHECK(!validate_glow(&bad));
    bad = g; bad.pulse_min_factor = -0.01f; CHECK(!validate_glow(&bad));
    bad = g; bad.pulse_min_factor = 1.01f; CHECK(!validate_glow(&bad));
    bad = g; bad.flags = 1; CHECK(!validate_glow(&bad));
    bad = g; bad.reserved = 1; CHECK(!validate_glow(&bad));
}

void test_book_links_and_tracker() {
    // GlowBook multi-owner tie-break & cleanup
    GlowBook book;
    KilnRenderGlow g1{sizeof(KilnRenderGlow), 500, 0xFF0000, 1.0f, 0.0f, 1.0f, 0, 0};
    KilnRenderGlow g2{sizeof(KilnRenderGlow), 500, 0x0000FF, 3.0f, 0.0f, 1.0f, 0, 0};
    book.set(10, g1);
    CHECK(book.target_count() == 1 && book.effective().at(500).rgb == 0xFF0000);
    book.set(20, g2);
    CHECK(book.target_count() == 1 && book.effective().at(500).rgb == 0x0000FF);
    CHECK(book.clear_owner(20));
    CHECK(book.target_count() == 1 && book.effective().at(500).rgb == 0xFF0000);
    CHECK(book.clear(10, 500));
    CHECK(book.empty());

    // 1-hop (sword / bow) and 2-hop (dual-wield dagger blade -> wrapper -> player) resolution
    LinkTable<kLinkCap> links;
    HandSlotTable<kHandCap> hands;
    const uint32_t player = 1001, sword = 2001, shield = 2002, dagger_wrap = 2003, dagger_r = 2004, dagger_l = 2005;
    links.put(sword, player, 10);
    links.put(shield, player, 10);
    links.put(dagger_wrap, player, 10);
    links.put(dagger_r, dagger_wrap, 10);
    links.put(dagger_l, dagger_wrap, 10);
    hands.mark(sword, 10);
    hands.mark(dagger_r, 10);
    hands.mark(dagger_l, 10);
    // Shield is ArmL -> NOT marked in HandSlotTable
    auto is_target = [&](uint32_t id) { return id == player; };
    CHECK(hands.is_hand(sword, 10, kFreshSteps));
    CHECK(!hands.is_hand(shield, 10, kFreshSteps));
    CHECK(resolve_glow_owner(links, sword, 10, kFreshSteps, is_target) == player);
    CHECK(resolve_glow_owner(links, dagger_r, 10, kFreshSteps, is_target) == player);
    CHECK(resolve_glow_owner(links, dagger_l, 10, kFreshSteps, is_target) == player);
    // Purge after kKeepSteps
    links.purge(10 + kKeepSteps + 1, kKeepSteps);
    hands.purge(10 + kKeepSteps + 1, kKeepSteps);
    CHECK(!hands.is_hand(sword, 10 + kKeepSteps + 1, kFreshSteps));
    CHECK(resolve_glow_owner(links, sword, 10 + kKeepSteps + 1, kFreshSteps, is_target) == 0);

    // Hash-collision across purge regression: small Cap=16 table forces collisions; expiring earlier entries must not
    // sever probe chains for still-live later entries, and heavy churn triggers clean compaction.
    {
        LinkTable<16> small_links;
        HandSlotTable<16> small_hands;
        for (uint32_t i = 1; i <= 10; ++i) {
            small_links.put(i, 900 + i, (i <= 5) ? 10 : 20);
            small_hands.mark(i, (i <= 5) ? 10 : 20);
        }
        // Step 20 with keep=5 expires 1..5 while keeping 6..10 live (triggers >Cap/4 compaction too!)
        small_links.purge(20, 5);
        small_hands.purge(20, 5);
        for (uint32_t i = 1; i <= 5; ++i) {
            CHECK(small_links.parent_of(i, 20, 3) == 0);
            CHECK(!small_hands.is_hand(i, 20, 3));
        }
        for (uint32_t i = 6; i <= 10; ++i) {
            CHECK(small_links.parent_of(i, 20, 3) == 900 + i);
            CHECK(small_hands.is_hand(i, 20, 3));
        }
        // Expiring a single colliding entry (below compaction threshold) also preserves probe chain via tombstones.
        small_links.put(100, 1000, 21);
        small_hands.mark(100, 21);
        small_links.purge(26, 5);  // expires 6..10 (26 - 20 > 5), keeps 100 (26 - 21 <= 5)
        small_hands.purge(26, 5);
        CHECK(small_links.parent_of(100, 26, 6) == 1000);
        CHECK(small_hands.is_hand(100, 26, 6));
    }

    // Step-0 freshness regression: an unwritten/cleared slot (encoded step 0) must NEVER look fresh at step 0..3,
    // and HandSlotTable::unmark clears immediately without breaking colliding probe chains.
    {
        LinkTable<16> zero_links;
        HandSlotTable<16> zero_hands;
        CHECK(!zero_links.has_any() && !zero_hands.has_any());
        CHECK(zero_links.parent_of(42, 0, kFreshSteps) == 0);
        CHECK(!zero_hands.is_hand(42, 0, kFreshSteps));
        zero_links.put(42, 99, 0);
        zero_hands.mark(42, 0);
        zero_hands.mark(58, 0);  // collides in Cap=16
        CHECK(zero_links.parent_of(42, 0, kFreshSteps) == 99);
        CHECK(zero_hands.is_hand(42, 0, kFreshSteps) && zero_hands.is_hand(58, 0, kFreshSteps));
        zero_hands.unmark(42);
        CHECK(!zero_hands.is_hand(42, 0, kFreshSteps));
        CHECK(zero_hands.is_hand(58, 0, kFreshSteps));  // probe chain preserved!
        zero_links.purge(0, kKeepSteps);
        zero_hands.purge(0, kKeepSteps);
        CHECK(zero_links.parent_of(42, 0, kFreshSteps) == 99);
        CHECK(zero_hands.is_hand(58, 0, kFreshSteps));
    }

    // AppliedTracker lifecycle: set -> steady (no redundant marks) -> pulse change -> handle change -> unequip -> clear
    AppliedTracker tr;
    std::vector<DirtyMark> marks;
    const uintptr_t R = 0x10000;
    const PackedGlow p1{pack_rgb565(0xFF6E14), 32};
    const PackedGlow p2{pack_rgb565(0xFF6E14), 48};

    CHECK(tr.observe_weapon(sword, player, R, 0x0100002Au, p1, 10, marks));
    CHECK(marks.size() == 1 && marks[0].handle == 0x0100002Au);
    marks.clear();

    // Steady next step: 0 extra dirty marks!
    CHECK(!tr.observe_weapon(sword, player, R, 0x0100002Au, p1, 11, marks));
    CHECK(marks.empty());

    // Pulse step changes packed intensity: 1 dirty mark!
    CHECK(tr.observe_weapon(sword, player, R, 0x0100002Au, p2, 12, marks));
    CHECK(marks.size() == 1 && marks[0].handle == 0x0100002Au);
    marks.clear();

    // Model recreated with new handle/generation: marks both old & new!
    CHECK(tr.observe_weapon(sword, player, R, 0x0200002Bu, p2, 13, marks));
    CHECK(marks.size() == 2 && marks[0].handle == 0x0100002Au && marks[1].handle == 0x0200002Bu);
    marks.clear();

    // Owner cleared: immediate sweep marks old handle to zero GPU bits!
    CHECK(tr.sweep(14, [](KilnEntity) { return false; }, marks));
    CHECK(marks.size() == 1 && marks[0].handle == 0x0200002Bu && tr.count() == 0);
    marks.clear();

    // Despawned weapon (not observed during step 21 -> swept on step 22)
    CHECK(tr.observe_weapon(dagger_r, player, R, 0x01000010u, p1, 20, marks));
    marks.clear();
    CHECK(!tr.sweep(21, [&](KilnEntity o) { return o == player; }, marks));  // 1 step grace
    CHECK(tr.sweep(22, [&](KilnEntity o) { return o == player; }, marks));   // missed whole step 21 -> swept
    CHECK(marks.size() == 1 && marks[0].handle == 0x01000010u && tr.count() == 0);
    marks.clear();

    // Same-step (renderer, index) handle reuse across distinct weapon entities evicts the stale entry
    // so UploadTable never contains duplicate/stale packed glows for the recycled index.
    CHECK(tr.observe_weapon(sword, player, R, 0x01000030u, p1, 30, marks));
    marks.clear();
    CHECK(tr.observe_weapon(dagger_r, player, R, 0x02000030u, p2, 30, marks));  // same index 0x30, new generation!
    CHECK(tr.count() == 1);
    std::vector<UploadEntry> ups;
    tr.build_uploads(ups);
    CHECK(ups.size() == 1 && ups[0].index == 0x30u && ups[0].packed == p2.to_u32());
    // prune_dead evicts destroyed handles before recycled-index uploads without generating spurious marks.
    CHECK(tr.prune_dead([](uintptr_t, uint32_t) { return false; }));
    CHECK(tr.count() == 0);
}

void test_upload_table_concurrent() {
    UploadTable<kUploadCap> tbl;
    CHECK(tbl.empty_fast());
    CHECK(!tbl.lookup(0x1000, 7).active());

    std::atomic<bool> stop{false};
    std::thread reader1([&] {
        while (!stop.load(std::memory_order_relaxed)) {
            const PackedGlow g = tbl.lookup(0x2000, 42);
            if (g.active()) {
                // Must always observe a self-consistent pair (never torn between colour A and B)
                CHECK((g.rgb565 == 0xF800 && g.intensity7 == 32) || (g.rgb565 == 0x001F && g.intensity7 == 96));
            }
        }
    });
    // Second concurrent writer calling clear() exercises UploadTable's write_mu_ serialization (main thread clear vs world thread publish).
    std::thread clearer([&] {
        while (!stop.load(std::memory_order_relaxed)) tbl.clear();
    });

    for (int i = 0; i < 4000; ++i) {
        const UploadEntry e = (i & 1)
            ? UploadEntry{0x2000, 42, PackedGlow{0xF800, 32}.to_u32()}
            : UploadEntry{0x2000, 42, PackedGlow{0x001F, 96}.to_u32()};
        tbl.publish(&e, 1);
    }
    stop.store(true, std::memory_order_relaxed);
    clearer.join();
    reader1.join();
    tbl.clear();
    CHECK(tbl.empty_fast());
}

void test_spirv_patcher(const char* dump_path, const char* dump_collision_path) {
    // 1. Valid fixture with OpCopyLogical -> patched + verified offsets + downstream OpPhi predecessor rewrite + NaN-safe Fresnel
    {
        auto spv = build_gbuffer_fixture();
        CHECK(candidate(spv.data(), spv.size()));
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::patched);
        CHECK(info.sites == 1 && info.member3_offset == 40 && info.member4_offset == 44);
        CHECK(info.em_phi_id == 61 && info.exposure_id == 48);
        CHECK(out.size() > spv.size() && out[3] == spv[3] + 57);
        // Verify injected Fresnel uses NaN-safe InverseSqrt(NMax(dot(V,V), eps)) + NClamp instead of Normalize/FClamp
        bool saw_inv_sqrt = false, saw_nmax = false, saw_nclamp = false;
        for (size_t i = 5; i < out.size();) {
            const uint32_t wc = out[i] >> 16, op = out[i] & 0xFFFFu;
            if (op == 12 && wc >= 5) {  // OpExtInst
                if (out[i + 4] == 32) saw_inv_sqrt = true;
                if (out[i + 4] == 80) saw_nmax = true;
                if (out[i + 4] == 81) saw_nclamp = true;
            }
            i += wc;
        }
        CHECK(saw_inv_sqrt && saw_nmax && saw_nclamp);
        if (dump_path && dump_path[0]) {
            std::ofstream f(dump_path, std::ios::binary);
            f.write(reinterpret_cast<const char*>(out.data()), std::streamsize(out.size() * 4));
        }
    }
    // 1b. Literal collision & OpLine-between-OpPhis regression: OpSwitch case literal and OpArrayLength member index
    // both numerically equal id_em_phi (61), and OpLine sits between two OpPhis in merge_blk; spirv-val verifies output!
    {
        FixtureOpts opt;
        opt.literal_collision_em_phi = true;
        opt.opline_between_phis = true;
        opt.array_length_literal_collision = true;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::patched);
        bool saw_switch_61 = false, saw_arrlen_61 = false;
        for (size_t i = 5; i < out.size();) {
            const uint32_t wc = out[i] >> 16, op = out[i] & 0xFFFFu;
            if (op == 251 && wc == 5) {
                CHECK(out[i + 3] == info.em_phi_id);  // literal case 61 preserved!
                saw_switch_61 = true;
            }
            if (op == 68 && wc == 5) {
                CHECK(out[i + 4] == info.em_phi_id);  // OpArrayLength member literal 61 preserved!
                saw_arrlen_61 = true;
            }
            i += wc;
        }
        CHECK(saw_switch_61 && saw_arrlen_61);
        if (dump_collision_path && dump_collision_path[0]) {
            std::ofstream f(dump_collision_path, std::ios::binary);
            f.write(reinterpret_cast<const char*>(out.data()), std::streamsize(out.size() * 4));
        }
    }
    // 2. Valid fixture without OpCopyLogical (direct OpLoad)
    {
        FixtureOpts opt;
        opt.use_copy_logical = false;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::patched);
        CHECK(info.member3_offset == 40 && info.member4_offset == 44);
    }
    // 3. Reserved-bit violation on member 3 -> Verdict::reserved_bits
    {
        FixtureOpts opt;
        opt.read_reserved_m3 = true;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::reserved_bits);
        CHECK(out.empty());
    }
    // 4. Reserved-bit violation on member 4 -> Verdict::reserved_bits
    {
        FixtureOpts opt;
        opt.read_reserved_m4 = true;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::reserved_bits);
        CHECK(out.empty());
    }
    // 4b. Second OpCompositeExtract of member 3 reading reserved bits -> Verdict::reserved_bits
    {
        FixtureOpts opt;
        opt.second_extract_m3_reserved = true;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::reserved_bits);
        CHECK(out.empty());
    }
    // 4c. Direct and chained OpAccessChain into member 3/4 -> Verdict::reserved_bits
    {
        FixtureOpts opt;
        opt.direct_access_chain_m4 = true;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::reserved_bits);
        CHECK(out.empty());
    }
    {
        FixtureOpts opt;
        opt.chained_access_chain_m3 = true;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::reserved_bits);
        CHECK(out.empty());
    }
    // 4c2. Aliasing member 3 & member 4 byte offsets -> refused (no_site)
    {
        FixtureOpts opt;
        opt.aliasing_m3_m4_offsets = true;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::no_site);
        CHECK(out.empty());
    }
    // 4d. OpLoopMerge in highlight merge block -> refused (never splits a loop header)
    {
        FixtureOpts opt;
        opt.loop_merge_in_merge_block = true;
        auto spv = build_gbuffer_fixture(opt);
        std::vector<uint32_t> out;
        Info info;
        CHECK(patch(spv.data(), spv.size(), &out, &info) == Verdict::no_site);
        CHECK(out.empty());
    }
    // 5. No highlight block -> Verdict::no_site
    {
        FixtureOpts opt;
        opt.include_highlight = false;
        auto spv = build_gbuffer_fixture(opt);
        Info info;
        CHECK(patch(spv.data(), spv.size(), nullptr, &info) == Verdict::no_site);
    }
    // 6. Missing Location 5 output -> not_candidate
    {
        FixtureOpts opt;
        opt.include_loc5_out = false;
        auto spv = build_gbuffer_fixture(opt);
        CHECK(!candidate(spv.data(), spv.size()));
        CHECK(patch(spv.data(), spv.size(), nullptr, nullptr) == Verdict::not_candidate);
    }
    // 7. Wrong ArrayStride -> not_candidate
    {
        FixtureOpts opt;
        opt.stride = 64;
        auto spv = build_gbuffer_fixture(opt);
        CHECK(!candidate(spv.data(), spv.size()));
    }
    // 8. Truncated / bad magic / null -> rejected cleanly without OOB reads
    {
        auto spv = build_gbuffer_fixture();
        CHECK(patch(nullptr, 0, nullptr, nullptr) == Verdict::not_candidate);
        CHECK(patch(spv.data(), 3, nullptr, nullptr) == Verdict::not_candidate);
        auto bad_magic = spv;
        bad_magic[0] = 0x12345678u;
        CHECK(patch(bad_magic.data(), bad_magic.size(), nullptr, nullptr) == Verdict::not_candidate);
        auto trunc = spv;
        trunc.resize(spv.size() - 7);
        const Verdict v = patch(trunc.data(), trunc.size(), nullptr, nullptr);
        CHECK(v == Verdict::malformed || v == Verdict::not_candidate);
    }
}

}  // namespace

int main(int argc, char** argv) {
    test_packing_and_words();
    test_pulse_and_validation();
    test_book_links_and_tracker();
    test_upload_table_concurrent();
    test_spirv_patcher(argc > 1 ? argv[1] : nullptr, argc > 2 ? argv[2] : nullptr);
    std::printf("mesh_glow_test: %d checks passed\n", g_checks);
    return 0;
}
