// SPDX-License-Identifier: MIT
#include <array>
#include <cassert>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include "services/kiln_playerstate.h"

struct Slots {
    uint64_t equipment[20], held;
    uint32_t item, bars[2];
    uint8_t hotbar;
};
static Slots slots{};
static std::array<int, 20> g_equip_names;
static uint32_t pages[4][8][3];
static int reads;
enum Comp { C_SLOTS, C_INV };
static const uint8_t* comp_of(uintptr_t world, Comp c, uint32_t id, uint64_t* size = nullptr) {
    assert(world == 1);
    if (c == C_SLOTS) return id == 7 ? reinterpret_cast<const uint8_t*>(&slots) : nullptr;
    assert(id >= 1 && id <= 4);
    ++reads;
    *size = sizeof pages[0];
    return reinterpret_cast<const uint8_t*>(&pages[id - 1]);
}
static void ensure() {}
static uintptr_t read_world_here() { return 1; }
static bool seh_copy(const void* from, void* to, size_t size) { std::memcpy(to, from, size); return true; }
#include "field.inc"
static struct {
    Field slot_equipment{offsetof(Slots, equipment)}, slot_held_slot{offsetof(Slots, held), 8},
          slot_held_item{offsetof(Slots, item), 4}, slot_bars{offsetof(Slots, bars)}, slot_hotbar{offsetof(Slots, hotbar), 1};
} L;
#include "equipment.inc"

int main() {
    for (uint32_t i = 0; i < 20; ++i) {
        slots.equipment[i] = (i / 8 + 1) | (uint64_t(i % 8) << 32);
        pages[i / 8][i % 8][0] = 100 + i;
        pages[i / 8][i % 8][1] = 200 + i;
    }
    slots.hotbar = 11;
    slots.bars[1] = 4;
    pages[3][3][0] = 500;
    KilnPlayerEquipment all{}, selected{};
    all.size = selected.size = sizeof all;
    assert(t_equipment(7, &all) == KILN_OK && reads == 21);
    constexpr uint32_t mask = (1u << 12) | (1u << 15);
    reads = 0;
    assert(kSpellEquipment.read(7, mask, &selected) == KILN_OK && reads == 3);
    assert(all.held_item == 500 && selected.held_item == all.held_item && all.held_slot == selected.held_slot);
    assert(selected.count == 20 && selected.count == all.count);
    for (uint32_t i = 0; i < selected.count; ++i) {
        assert(all.items[i] == 100 + i && all.stack[i] == 200 + i);
        const bool wanted = (mask & (1u << i)) != 0;
        assert(selected.items[i] == (wanted ? all.items[i] : 0));
        assert(selected.stack[i] == (wanted ? all.stack[i] : 0));
    }
    slots.held = 4;
    slots.item = 600;
    slots.equipment[12] = 0;
    reads = 0;
    assert(kSpellEquipment.read(7, mask, &selected) == KILN_OK && reads == 1);
    assert(selected.held_item == 600 && selected.items[12] == 0 && selected.items[15] == 115);
    assert(kSpellEquipment.read(8, mask, &selected) == KILN_ERR_NOT_FOUND);
    selected.size = 8;
    assert(kSpellEquipment.read(7, mask, &selected) == KILN_ERR_INVALID_ARGUMENT);
    std::puts("spell equipment: 21 full / 3 selected inventory reads, held action and missing slot OK");
}
