// SPDX-License-Identifier: MIT
// Where keen::ItemInfo keeps what kiln.items reads per build, from the running game's reflection (kiln.types), instead of
// an offset compiled in. itemLevelRange (two u32: min, max): 0x674 on server 26430253 / client 26430625, 0x678 on server
// 27054986, which grew the struct's middle by 4 bytes (sequences .. armorSetup moved; its size, rarity 0x17, category
// 0xcc, equipment 0x104 and debugName 0x820 stayed). The items catalog (engine.cpp) and gear writes (gear.cpp) both read
// it here, so they agree by construction. Host test: tests/item_info_test.cpp.
#pragma once
#include <cstdint>

#include "kiln_game_enum.hpp"

namespace kitems::item_info {

// The byte offset of ItemInfo.itemLevelRange, or -1 when kiln.types or the field is missing or it is not 8 bytes.
inline int64_t level_range(const KilnTypesApi* t) {
    uint64_t at = 0;
    uint32_t size = 0;
    return kiln::game_enum::field(t, "keen::ItemInfo", "itemLevelRange", &at, &size) && size == 8 && at <= 0x10000
               ? static_cast<int64_t>(at)
               : -1;
}

// ItemInfo.itemClassAlignment (keen::ItemClassAlignmentType, one byte; since Kiln 1.0): where it is, and the numbers of the
// three classes on this build, by name. at -1: the field is missing or no byte, and no item has a class.
struct ClassField {
    int64_t at = -1;
    int64_t value[3] = {-1, -1, -1};  // Warrior, Mage, Ranger
};
inline ClassField class_field(const KilnTypesApi* t) {
    ClassField f;
    uint64_t at = 0;
    uint32_t size = 0;
    if (!kiln::game_enum::field(t, "keen::ItemInfo", "itemClassAlignment", &at, &size) || size != 1 || at > 0x10000) return f;
    f.at = static_cast<int64_t>(at);
    const char* names[3] = {"Warrior", "Mage", "Ranger"};
    for (int i = 0; i < 3; ++i) f.value[i] = kiln::game_enum::value(t, "keen::ItemClassAlignmentType", names[i]);
    return f;
}
// KilnItemInfo.item_class of the game's byte: 1 Warrior, 2 Mage, 3 Ranger, 0 for None and a value no name here has.
inline uint8_t class_of(const ClassField& f, uint8_t raw) {
    for (uint8_t i = 0; i < 3; ++i)
        if (f.value[i] == raw) return static_cast<uint8_t>(i + 1);
    return 0;
}

}  // namespace kitems::item_info
