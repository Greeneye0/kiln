// SPDX-License-Identifier: MIT
// Public server reads and the production engine walk over synthetic GetComponent pages.
#include "gf_test_shim.h"
#include <cstdio>
// Fail loudly if a read ever reaches the unrelated Windows lab timing or selftest file paths.
struct LARGE_INTEGER { long long QuadPart; };
void QueryPerformanceCounter(LARGE_INTEGER*) { std::abort(); }
void QueryPerformanceFrequency(LARGE_INTEGER*) { std::abort(); }
FILE* _wfopen(const char*, const wchar_t*) { std::abort(); }
#include "../items.cpp"
#include <array>
#include <map>

namespace kitems {
uint32_t stamp_for(uint32_t, uint32_t) { std::abort(); }
uint64_t history_read_begin() { return 7; }
void history_read_marks(const KilnItemsSlot*, uint32_t n, uint64_t stamp, uint64_t* marks) {
    std::fill_n(marks, n, stamp);
}
}

int main() {
    int checks = 0, failed = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failed; std::printf("FAIL %d %s\n", __LINE__, #x); } } while (0)
    KilnApi api{};
    api.on_tick_thread = [] { return true; };
    g_api = &api; g_owner = 1; g_world.store(1);
    E.read_ok = true; E.setup_initialized = 0x53;
    // 1.0: the move queue must reject an incomplete or ambiguous chest request and keep the full witness.
    uint8_t tx[16]{};
    g_tx = tx; E.tx_ok = E.move_ok = true; g_program = KILN_ITEMS_PROGRAM_RUNNING;
    KilnItemsChestMoveRequest req{};
    auto& m = req.checked.base;
    m.size = sizeof req;
    m.flags = KILN_ITEMS_MOVE_CHECKED | KILN_ITEMS_MOVE_CHEST;
    m.from = 1; m.to = 5000; m.slot = KILN_SLOT_ID(2, 1); m.to_slot = KILN_SLOT_ID(5001, 2); m.count = 1;
    req.checked.source = {17, 3, 0, 0};
    req.chest = {1, 64, 20, 0x4000000700000003ull};
    auto submit = [&] { return move_submit(1, &m, nullptr, nullptr, nullptr, nullptr); };
    const auto valid = req;
    m.size = sizeof req.checked; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    CHECK(submit() == KILN_ERR_UNAVAILABLE && g_move_pending.empty());
    E.commit_guards_ok = true;
    m.flags = KILN_ITEMS_MOVE_CHEST; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    m.flags |= KILN_ITEMS_MOVE_ACTIONBAR; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    req.chest.player = 2; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    req.chest.chest_serial = 0; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    req.chest.handle = 0; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    m.to = 2; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    m.to_slot = 0; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    m.count = 2; CHECK(submit() == KILN_ERR_INVALID_ARGUMENT); req = valid;
    CHECK(g_move_pending.empty());
    CHECK(submit() == KILN_OK && g_move_pending.size() == 1 &&
          g_move_pending.front().job.chest.chest_serial == req.chest.chest_serial &&
          g_move_pending.front().job.chest.joined_step == 20 && g_move_pending.front().job.chest.handle == 64);
    drop_moves_locked(1);
    CHECK(g_move_pending.empty() && g_move_done.size() == 1 && g_move_done.front().status == KILN_ITEMS_DROPPED &&
          g_move_done.front().message[0] && !g_move_done.front().done && !g_move_done.front().change_count);
    g_move_done.clear();
    sync_queue_flags_locked();
    g_tx = nullptr; E.tx_ok = E.move_ok = false; g_program = KILN_ITEMS_PROGRAM_NONE;
    std::map<uint32_t, std::array<uint8_t, kSetupSize>> setups;
    std::map<uint32_t, std::array<uint8_t, kInventorySize>> pages;
    uint32_t shortened = 0;
    gf_test_shim::reset();
    uint32_t missing = 99;
    CHECK(t_read(1, nullptr, nullptr, 0, &missing) == KILN_ERR_UNAVAILABLE && missing == 0);
    auto component = kiln::gate::functions::world::getComponent::set_fake(
        [&](void* out, void*, uint32_t hash, uint32_t e) -> void* {
            auto& ps = *static_cast<PtrSize*>(out);
            ps = {};
            if (hash == kHashInventorySetup && setups.count(e)) ps = {setups[e].data(), kSetupSize};
            if (hash == kHashInventory && pages.count(e)) ps = {pages[e].data(), kInventorySize};
            if (ps.ptr && e == shortened) --ps.size;
            return out;
        });
    const auto link = [&](uint32_t e, int i, uint32_t id, uint8_t category = 0) {
        auto& s = setups[e];
        s[E.setup_initialized] = 1;
        std::memcpy(s.data() + i * 4, &id, 4);
        s[0x40 + i] = category;
    };
    KilnItemsSlot slots[KILN_ITEMS_MAX_INVENTORIES * kSlotsPerPage]{};
    KilnItemsInventory info{}; info.size = sizeof info;
    uint32_t n = 99;
    const auto read = [&] { n = 99; return t_read(1, &info, slots, std::size(slots), &n); };
    CHECK(read() == KILN_ERR_NOT_FOUND && n == 0);
    uint64_t marks[24]{1};
    CHECK(t_read_marked(1, &info, slots, marks, 1, &n) == KILN_ERR_NOT_FOUND && !n && !marks[0]);
    link(1, 0, 100); pages[100] = {};
    CHECK(read() == KILN_OK && n == 8 && info.used_slots == 0);
    link(1, 1, 2, 5);
    CHECK(read() == KILN_ERR_UNAVAILABLE && n == 0);
    link(2, 0, 101);
    CHECK(read() == KILN_ERR_UNAVAILABLE && n == 0);
    marks[0] = 1;
    CHECK(t_read_marked(1, &info, slots, marks, 16, &n) == KILN_ERR_UNAVAILABLE && n == 0 && !marks[0]);
    CHECK(read_all(1).empty());
    // Internal best-effort callers still get the readable prefix and an empty placeholder.
    ReadOut ro{}; ro.slots = slots; ro.capacity = 16;
    unsigned long code = 0;
    CHECK(read_inventory(1, nullptr, 1, &ro, &code) && ro.found && ro.written == 16);
    pages[101][0] = 17; pages[101][4] = 3;
    link(1, 2, 101); link(1, 3, 2, 5);  // repeated leaf and virtual link
    CHECK(read() == KILN_OK && n == 16 && info.used_slots == 1 && slots[8].link == 1 && slots[8].count == 3);
    CHECK(t_read_marked(1, &info, slots, marks, 8, &n) == KILN_ERR_BUFFER_TOO_SMALL &&
          n == 8 && info.slot_total == 16 && marks[7] == 7);
    CHECK(read_all(1).size() == 16);
    // Two real pages with the same item, both under link 1. The repeated Virtual link is not another copy.
    link(2, 1, 102);
    CHECK(t_read(1, &info, nullptr, 0, &n) == KILN_ERR_UNAVAILABLE && n == 0);
    slots[0].item = 123;
    CHECK(t_read_marked(1, &info, slots, marks, 8, &n) == KILN_ERR_UNAVAILABLE && n == 0 && !marks[7]);
    CHECK(slots[0].item == 123);
    pages[102][0] = 17; pages[102][4] = 5;
    CHECK(t_read(1, &info, nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 0 && info.slot_total == 24);
    slots[17].item = 456;
    CHECK(t_read_marked(1, &info, slots, marks, 17, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 17 &&
          info.slot_total == 24 && info.used_slots == 2 && marks[16] == 7 && slots[16].count == 5);
    CHECK(!slots[0].item && slots[17].item == 456);
    CHECK(t_read_marked(1, &info, slots, marks, 24, &n) == KILN_OK && n == 24 && marks[23] == 7 &&
          slots[8].link == 1 && slots[16].link == 1 && slots[8].slot != slots[16].slot &&
          slots[8].item == slots[16].item && slots[8].count + slots[16].count == 8);
    CHECK(read_all(1).size() == 24);
    setups[2][kSetupFlags] = 1;
    CHECK(read() == KILN_ERR_UNAVAILABLE && n == 0);
    setups[2][kSetupFlags] = 0;
    StorageGuards guards{};
    guards.contains = [](uint32_t e) { return e == 102; };
    guards.root = [](uint32_t e) -> uint32_t { return e == 102 ? 1202 : 0; };
    storage_guards.store(&guards);
    std::memset(slots, 0, sizeof slots);
    slots[0].item = 123;
    CHECK(t_read(1, &info, nullptr, 0, &n) == KILN_ERR_UNAVAILABLE && !n);
    CHECK(t_read_marked(1, &info, slots, marks, 8, &n) == KILN_ERR_UNAVAILABLE && !n && !marks[7]);
    CHECK(slots[0].item == 123);
    CHECK(t_read_marked(1, &info, slots, marks, 24, &n) == KILN_ERR_UNAVAILABLE && !n &&
          !marks[0] && !marks[16] && !marks[23]);
    CHECK(slots[0].item == 123 && !slots[8].item && !slots[16].item);
    link(1202, 0, 102);
    CHECK(t_read(1202, &info, slots, 8, &n) == KILN_OK && n == 8 && slots[0].count == 5);
    // A normal multi-page container with preview and indestructible-while-full flags remains readable.
    link(1210, 0, 101, 4); link(1210, 1, 103, 4);
    setups[1210][kSetupFlags] = 0x0c;
    pages[103][0] = 17; pages[103][4] = 8;
    CHECK(t_read(1210, &info, slots, 16, &n) == KILN_OK && n == 16 && info.setup_flags == 0x0c &&
          info.used_slots == 2 && slots[0].count + slots[8].count == 11);
    CHECK(info.inventories[0] == 101 && info.inventories[1] == 103 &&
          slots[0].slot == KILN_SLOT_ID(101, 0) && slots[8].slot == KILN_SLOT_ID(103, 0));
    storage_guards.store(nullptr);
    for (auto e : {1u, 2u, 101u, 102u}) {
        shortened = e;
        CHECK(read() == KILN_ERR_UNAVAILABLE && n == 0);
    }
    shortened = 0;
    setups[2][E.setup_initialized] = 0;
    CHECK(read() == KILN_ERR_UNAVAILABLE && n == 0);
    link(2, 1, 3, 5); link(3, 0, 4, 5); link(4, 0, 102); pages[102] = {};
    CHECK(read() == KILN_OK && n == 24 && slots[16].link == 1);
    link(4, 1, 5, 5); link(5, 0, 103); pages[103] = {};
    CHECK(read() == KILN_ERR_UNAVAILABLE && n == 0);
    setups.clear();
    for (uint32_t i = 0; i < KILN_ITEMS_MAX_INVENTORIES; ++i) {
        link(1, i / 16, 2 + i / 16, 5);
        link(2 + i / 16, i % 16, 100 + i); pages[100 + i] = {};
    }
    link(1, 2, 100);
    CHECK(read() == KILN_OK && n == std::size(slots));
    link(1, 2, 200); pages[200] = {};
    CHECK(read() == KILN_ERR_UNAVAILABLE && n == 0);
    std::printf("inventory read runtime: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
