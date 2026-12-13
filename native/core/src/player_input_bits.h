// SPDX-License-Identifier: MIT
#pragma once

#include <cstdint>
#include <string_view>
#include "../abi/services/kiln_types.h"

namespace kiln {

// The button numbers only describe masks over PlayerInputType. A same-width scalar or a mask
// over a different enum cannot be read or modified with those numbers.
inline bool player_input_mask(const KilnTypesApi& types, const KilnType* type) {
    for (int i = 0; type && i < 8; ++i) {
        KilnTypeInfo info{};
        info.size = sizeof info;
        if (types.type_info(type, &info) != KILN_OK || info.type_size != sizeof(uint64_t)) return false;
        if (info.kind != KILN_TYPE_TYPEDEF) {
            constexpr std::string_view buttons = "keen::ecs::PlayerInputType";
            return info.kind == KILN_TYPE_BITMASK64 && info.inner &&
                   info.inner == types.type_by_name({buttons.data(), buttons.size()});
        }
        type = info.inner;
    }
    return false;
}

// A named control is usable only if it has a bit to itself. Check even
// unrelated enum entries before reading, suppressing or synthesizing it.
inline int64_t player_input_index(const KilnTypesApi& types, const KilnType* type, std::string_view name) {
    KilnTypeInfo info{};
    for (int i = 0; type && i < 8; ++i) {
        info = {};
        info.size = sizeof info;
        if (types.type_info(type, &info) != KILN_OK) return -1;
        if (info.kind != KILN_TYPE_TYPEDEF) break;
        type = info.inner;
    }
    if (!type || info.kind != KILN_TYPE_ENUM) return -1;
    uint64_t seen = 0, shared = 0;
    int64_t index = -1;
    for (uint32_t i = 0; i < info.field_count; ++i) {
        KilnStr label{};
        int64_t value = 0;
        if (types.type_enum(type, i, &label, &value) != KILN_OK || !label.ptr) return -1;
        if (std::string_view(label.ptr, label.len) == name) {
            if (index >= 0 || value < 0 || value >= 64) return -1;
            index = value;
        }
        if (value < 0 || value >= 64) continue;
        const auto bit = uint64_t{1} << value;
        shared |= seen & bit;
        seen |= bit;
    }
    return index >= 0 && !(shared & (uint64_t{1} << index)) ? index : -1;
}

} // namespace kiln
