// SPDX-License-Identifier: MIT
// Pure input-copy/force rules for kiln.preview. No engine calls or borrowed pointers in Inputs.
#pragma once
#include <array>
#include <cstddef>
#include <cstdint>

namespace kpreview {
// The appearance prefix Kiln copies: the length the stock description's copy uses (sigdb preview/play.prefix_bytes, captured
// from that copy's `mov r8d, imm32` on every build); install refuses a build whose copy differs (character_preview.cpp), and
// Kiln's options record puts the camera right after it (OptionsLayout::camera).
inline constexpr size_t kPrefixBytes = 0x840;  // kiln-game-value: sigdb preview/play.prefix_bytes (checked equal at install)
struct InputLayout {
    uint32_t prefix = 0x8c0;
    uint32_t prefix_mask = 0x112c, selection_mask = 0x1130;
    uint32_t hair_color = 0x1114, beard_color = 0x1118;
    uint32_t setup = 0x1100;  // CharacterSetup copy; its first byte is the gender the description's GUID follows (2c)
    uint32_t bytes = 0x1134; // minimum readable prefix of G38UiPlayData, NOT its complete object size (layout_end)
};
struct Inputs {
    std::array<uint8_t, kPrefixBytes> prefix{};
    uint32_t prefix_mask = 0, selection_mask = 0, hair_color = 0, beard_color = 0;
    uint8_t gender = 0;
    uint64_t sequence = 0; // successful COPY sequence, not a produced frame or animation revision
};
using InputCopy = bool (*)(void* to, const void* from, size_t bytes);

inline uintptr_t force_result(uint32_t demand, uintptr_t result) {
    return demand ? (result & ~uintptr_t{0xff}) | uintptr_t{1} : result;
}
inline bool input_range(size_t bytes, size_t offset, size_t count) {
    return count <= bytes && offset <= bytes - count;
}
// The readable prefix of G38UiPlayData that copy_inputs needs: the end of the last field it reads, from the build's own
// offsets (0x1134 on 26430625, 0x113c on 27054636, where the play data's fields moved by 8), never one build's number.
// 0 when an offset is out of range.
inline uint32_t layout_end(const InputLayout& l) {
    const uint64_t ends[] = {uint64_t{l.prefix} + kPrefixBytes, uint64_t{l.prefix_mask} + 4, uint64_t{l.selection_mask} + 4,
                             uint64_t{l.hair_color} + 4, uint64_t{l.beard_color} + 4, uint64_t{l.setup} + 1};
    uint64_t end = 0;
    for (const uint64_t e : ends) end = e > end ? e : end;
    return end <= 0xffffffffu ? static_cast<uint32_t>(end) : 0;
}
inline bool valid_input_layout(const InputLayout& l) {
    return input_range(l.bytes, l.prefix, kPrefixBytes) && input_range(l.bytes, l.prefix_mask, 4) &&
           input_range(l.bytes, l.selection_mask, 4) && input_range(l.bytes, l.hair_color, 4) && input_range(l.bytes, l.beard_color, 4) &&
           input_range(l.bytes, l.setup, 1);
}

// The production caller encloses this complete operation in SEH. Build in local owned storage and publish only after
// every read succeeds. The injectable copier lets host tests model a fault after a partial read without dereferencing
// invalid host memory. On failure the caller gets no snapshot (sequence and owned bytes zero), never stale old output.
inline bool copy_inputs(const void* play, size_t readable, const InputLayout& l, uint64_t sequence, Inputs* out, InputCopy copy) {
    if (!out) return false;
    *out = {};
    if (!play || !copy || readable < l.bytes || !valid_input_layout(l)) return false;
    const auto* p = static_cast<const uint8_t*>(play);
    Inputs fresh;
    if (!copy(fresh.prefix.data(), p + l.prefix, fresh.prefix.size()) ||
        !copy(&fresh.prefix_mask, p + l.prefix_mask, 4) || !copy(&fresh.selection_mask, p + l.selection_mask, 4) ||
        !copy(&fresh.hair_color, p + l.hair_color, 4) || !copy(&fresh.beard_color, p + l.beard_color, 4) ||
        !copy(&fresh.gender, p + l.setup, 1)) return false;
    fresh.sequence = sequence;
    *out = fresh;
    return true;
}

// AppearancePrefix initializes all records via PrefixInit (writing 1.0f at +0x44 of every record) before resolving
// slot models, so non-zero bytes exist in the buffer even when all slots are empty. A record is populated iff its
// 16-byte primary model GUID at record offset 0 is non-zero (docs/re/building.md 3.2.2).
inline bool prefix_has_model(const std::array<uint8_t, kPrefixBytes>& prefix, uint32_t count, uint32_t stride,
                             uint32_t hidden = 0) {
    if (!count || count > 32 || stride < 16 || uint64_t{count} * stride > prefix.size()) return false;
    for (uint32_t i = 0; i != count; ++i) {
        if (hidden & (uint32_t{1} << i)) continue; // Update substitutes a zero GUID for a hidden slot
        const size_t base = static_cast<size_t>(i) * stride;
        for (size_t b = 0; b != 16; ++b)
            if (prefix[base + b]) return true;
    }
    return false;
}
} // namespace kpreview
