// SPDX-License-Identifier: MIT
// gate: exempt kiln record (checks the module byte span handed in by the two cookers)
// Structural checks shared by the VFX cooker and the UI mesh material cooker.
// Untrusted VFX hooks still require spvlink. Mesh code comes from validated templates.
#pragma once
#include <cstdint>
#include <cstring>
#include <string>

namespace kvb::module {
enum class Stage { compute, fragment, vertex };
inline std::string check(const uint8_t* data, size_t size, Stage stage, uint32_t group = 32, bool image_query = false) {
    constexpr uint32_t kMagic = 0x07230203;
    constexpr uint32_t kOpExtension = 10, kOpEntryPoint = 15, kOpExecutionMode = 16, kOpCapability = 17;
    constexpr uint32_t kExecLocalSize = 17, kOriginUpperLeft = 7, kGlCompute = 5, kFragment = 4;
    if (!data || size < 20 || size % 4) return "not whole SPIR-V words";
    const size_t n = size / 4;
    auto word = [&](size_t i) {
        uint32_t v;
        std::memcpy(&v, data + i * 4, 4);
        return v;
    };
    if (word(0) != kMagic) return "no SPIR-V magic";
    const uint32_t version = word(1);
    if (version < 0x00010000u || version > 0x00010500u || (version & 0xffu)) return "SPIR-V version is outside 1.0..1.5";
    const bool fragment = stage == Stage::fragment;
    const bool vertex = stage == Stage::vertex;
    bool entry = false, mode = false, shader = false;
    uint32_t entry_id = 0;
    for (size_t i = 5; i < n;) {
        const uint32_t w = word(i), op = w & 0xffff, wc = w >> 16;
        if (wc == 0 || i + wc > n) return "a broken instruction";
        if (op == kOpCapability) {
            if (wc != 2) return "a broken capability instruction";
            const uint32_t c = word(i + 1);
            if (c == 1) shader = true;
            // Shader, GroupNonUniform, GroupNonUniformArithmetic, SignedZeroInfNanPreserve: all that the game's 2,921 modules use
            if (c != 1 && c != 61 && c != 63 && c != 4466 && !(image_query && fragment && c == 50))
                return "capability " + std::to_string(c) + " is outside what the game's modules use";
        } else if (op == kOpExtension) {
            const char* s = reinterpret_cast<const char*>(data + (i + 1) * 4);
            const size_t cap = (wc - 1) * 4;
            if (strnlen(s, cap) != std::strlen("SPV_KHR_float_controls") || std::strncmp(s, "SPV_KHR_float_controls", cap) != 0)
                return "an extension outside what the game's modules use";
        } else if (op == kOpEntryPoint) {
            if (wc < 4 || word(i + 1) != (vertex ? 0u : fragment ? kFragment : kGlCompute)) {
                if (vertex) return "the entry point is not a vertex shader";
                return fragment ? "the entry point is not a fragment shader" : "the entry point is not a compute shader";
            }
            const char* s = reinterpret_cast<const char*>(data + (i + 3) * 4);
            const size_t nbytes = (wc - 3) * 4, len = strnlen(s, nbytes);
            if (len == nbytes) return "unterminated entry point name";
            if (!fragment && !vertex && (len != 7 || std::memcmp(s, "cs_main", 7) != 0)) return "the entry point is not cs_main";
            if (entry) return "more than one entry point";
            entry = true;
            entry_id = word(i + 2);
        } else if (op == kOpExecutionMode) {
            if (vertex) return "unexpected vertex execution mode";
            if (wc < 3 || !entry || word(i + 1) != entry_id) return "execution mode without its entry point";
            if (word(i + 2) == kExecLocalSize) {
                if (fragment || mode || wc != 6 || word(i + 3) != group || word(i + 4) != 1 || word(i + 5) != 1)
                    return fragment ? "LocalSize on a fragment shader" : "LocalSize is not " + std::to_string(group) + " 1 1";
                mode = true;
            } else if (word(i + 2) == kOriginUpperLeft) {
                if (!fragment || mode || wc != 3) return "unexpected OriginUpperLeft execution mode";
                mode = true;
            }
        }
        i += wc;
    }
    if (!entry) return "no entry point";
    if (!mode && !vertex) return fragment ? "no OriginUpperLeft" : "no LocalSize";
    if (!shader) return "no Shader capability";
    return "";
}
}  // namespace kvb::module
