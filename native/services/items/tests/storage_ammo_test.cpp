// SPDX-License-Identifier: MIT
// kiln.items.client v3 storage_cells, the pure part (storage_ammo_logic.h, GitHub #186) on the host, no game: the ABI
// layout the managed side mirrors, the argument check, which game answers are filled (only an empty answer for a slot
// selected in place whose selection names exactly the announced cell, never one where the world holds the page), the
// bytes written, and the sequence-locked table under a writer and readers on other threads.
//   tests/storage_ammo_test.sh                   ASan and UBSan
//   KILN_TSAN=1 tests/storage_ammo_test.sh       and ThreadSanitizer (needs ASLR off on new kernels: setarch -R)
#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <thread>
#include <vector>

#include "../storage_ammo_logic.h"

static int g_checks = 0, g_failed = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(c)) {                                                           \
            ++g_failed;                                                       \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);          \
        }                                                                     \
    } while (0)

using namespace kitems::storage_ammo;

static uint64_t cell(uint32_t page, uint8_t index) { return page | (static_cast<uint64_t>(index) << 32); }

static KilnItemsClientStorageCell C(uint64_t slot, uint32_t item, uint8_t equipment_slot) {
    KilnItemsClientStorageCell c{};
    c.slot = slot;
    c.item = item;
    c.equipment_slot = equipment_slot;
    return c;
}

static void layout() {
    CHECK(sizeof(KilnItemsClientStorageCell) == 16);
    CHECK(offsetof(KilnItemsClientStorageCell, item) == 8 && offsetof(KilnItemsClientStorageCell, equipment_slot) == 12);
    CHECK(sizeof(KilnItemsClientApi) == 104 && offsetof(KilnItemsClientApi, storage_cells) == KILN_ITEMS_CLIENT_API_V2_SIZE);
    CHECK(KILN_ITEMS_CLIENT_VERSION == 3u && KILN_ITEMS_CLIENT_MAX_STORAGE_CELLS == 4u);
}

static void argument_check() {
    const char* why = nullptr;
    KilnItemsClientStorageCell ok[2] = {C(cell(4100, 2), 0xc6b1b6e3, 14), C(cell(4101, 0), 0x55aa55aa, 15)};
    CHECK(cells_ok(ok, 2, &why));
    CHECK(cells_ok(nullptr, 0, &why));  // clears
    CHECK(!cells_ok(nullptr, 1, &why));
    KilnItemsClientStorageCell five[5] = {C(cell(1, 0), 1, 12), C(cell(1, 1), 1, 14), C(cell(1, 2), 1, 15), C(cell(1, 3), 1, 16),
                                          C(cell(1, 4), 1, 14)};
    CHECK(!cells_ok(five, 5, &why));
    CHECK(cells_ok(five, 4, &why));
    KilnItemsClientStorageCell bad = C(cell(0, 1), 7, 14);
    CHECK(!cells_ok(&bad, 1, &why));  // no page
    bad = C(cell(9, 8), 7, 14);
    CHECK(!cells_ok(&bad, 1, &why));  // index past a page's 8 cells
    bad = C(cell(9, 1), 0, 14);
    CHECK(!cells_ok(&bad, 1, &why));  // no item
    bad = C(cell(9, 1), 7, 5);
    CHECK(!cells_ok(&bad, 1, &why));  // worn armour is never selected in place
    bad = C(cell(9, 1), 7, 14);
    bad.reserved[1] = 1;
    CHECK(!cells_ok(&bad, 1, &why));
    KilnItemsClientStorageCell twice[2] = {C(cell(9, 1), 7, 15), C(cell(9, 2), 8, 15)};
    CHECK(!cells_ok(twice, 2, &why) && std::strstr(why, "twice"));
}

static void filling() {
    const KilnItemsClientStorageCell cells[2] = {C(cell(4100, 2), 0xc6b1b6e3, 14), C(cell(4101, 0), 0x55aa55aa, 15)};
    // the game's buffer: 20 bytes, then guard bytes that must stay untouched
    uint8_t buf[32];
    auto* out = reinterpret_cast<InstanceInfo*>(buf);

    // the issue's case: a plain Shroud Arrow III stack selected in storage page 4100 cell 2; the player's game holds no
    // such page, so the game answered all zero
    std::memset(buf, 0, sizeof buf);
    std::memset(buf + 20, 0xEE, sizeof buf - 20);
    CHECK(fill(14, cell(4100, 2), out, cells, 2));
    CHECK(out->slot == cell(4100, 2) && out->item == 0xc6b1b6e3 && out->pide == 0 && out->state == 0);
    for (size_t i = 20; i < sizeof buf; ++i) CHECK(buf[i] == 0xEE);

    // the spell slot from the other page
    std::memset(buf, 0, 20);
    CHECK(fill(15, cell(4101, 0), out, cells, 2) && out->item == 0x55aa55aa);

    // padding bytes 5..7 of the selection never decide (the game compares page and index only); the cell is written as
    // the game writes it, the selection's 8 bytes
    std::memset(buf, 0, 20);
    CHECK(fill(14, cell(4100, 2) | (0xABull << 48), out, cells, 2) && out->slot == (cell(4100, 2) | (0xABull << 48)));

    // the state is the game's: for slot 12 it sets bit 0 from the selection after an empty lookup, and fill keeps it
    const KilnItemsClientStorageCell bow[1] = {C(cell(4102, 3), 0x0b0b0b0b, 12)};
    std::memset(buf, 0, 20);
    out->state = 1;
    CHECK(fill(12, cell(4102, 3), out, bow, 1) && out->item == 0x0b0b0b0b && out->state == 1 && out->pide == 0);

    // the game found an item (a backpack stack, or a world that holds the page): never touched
    std::memset(buf, 0, 20);
    out->item = 0x1234;
    out->slot = cell(2023, 5);
    CHECK(!fill(14, cell(4100, 2), out, cells, 2) && out->item == 0x1234 && out->slot == cell(2023, 5));

    // a world that holds the page found the cell empty (the stack was used up; the server world of a hosting game):
    // the game wrote the cell with item 0, and the announcement, older than the debit, is never put back there
    std::memset(buf, 0, 20);
    out->slot = cell(4100, 2);
    CHECK(!fill(14, cell(4100, 2), out, cells, 2) && out->item == 0);
    // an item entity without an item (never written by the game, but not an empty answer either)
    std::memset(buf, 0, 20);
    out->pide = 5003;
    CHECK(!fill(15, cell(4101, 0), out, cells, 2) && out->item == 0);

    // another cell selected now (the player picked another stack the announcement has not caught up with)
    std::memset(buf, 0, 20);
    CHECK(!fill(14, cell(4100, 3), out, cells, 2) && out->item == 0);
    CHECK(!fill(14, cell(4101, 2), out, cells, 2) && out->item == 0);
    // the cell of the spell announced, asked for the arrow slot
    CHECK(!fill(14, cell(4101, 0), out, cells, 2) && out->item == 0);
    // nothing selected, a slot that is not selected in place, no cells
    CHECK(!fill(14, 0, out, cells, 2));
    CHECK(!fill(5, cell(4100, 2), out, cells, 2));
    CHECK(!fill(25, cell(4100, 2), out, cells, 2));
    CHECK(!fill(14, cell(4100, 2), out, cells, 0) && out->item == 0);
    CHECK(!fill(14, cell(4100, 2), nullptr, cells, 2));
}

static void layouts() {
    // the reflection of every pinned build (sigdb/types): ItemInstanceInfo {slotId 0, itemId 8, pide 12} of 20 bytes,
    // SlotSelection.equipment at 0, EquipmentSlotData's cells at 8 * slot
    LayoutFacts good{};
    good.info_size = 20;
    good.slot_at = 0, good.item_at = 8, good.pide_at = 12;
    good.slot_size = 8, good.item_size = 4, good.pide_size = 4;
    good.equipment_found = true;
    for (int i = 0; i < 4; ++i) {
        good.value[i] = kInPlaceSlots[i];
        good.cell_found[i] = true;
        good.cell_at[i] = 8u * kInPlaceSlots[i];
    }
    const char* why = nullptr;
    CHECK(layout_ok(good, &why));
    LayoutFacts f = good;
    f.info_size = 0;  // kiln.types has no such type
    CHECK(!layout_ok(f, &why) && std::strstr(why, "20 bytes"));
    f = good;
    f.pide_at = 16;
    CHECK(!layout_ok(f, &why) && std::strstr(why, "moved"));
    f = good;
    f.equipment_found = false;
    CHECK(!layout_ok(f, &why) && std::strstr(why, "SlotSelection"));
    f = good;
    f.value[2] = -1;  // Spell renamed
    CHECK(!layout_ok(f, &why) && std::strstr(why, "value"));
    f = good;
    f.value[1] = 13;
    CHECK(!layout_ok(f, &why));
    f = good;
    f.cell_at[3] = 136;
    CHECK(!layout_ok(f, &why) && std::strstr(why, "EquipmentSlotData"));
    for (int i = 0; i < 4; ++i) CHECK(in_place_slot(kInPlaceSlots[i]));
}

static void table_threads() {
    CellTable t;
    KilnItemsClientStorageCell got[KILN_ITEMS_CLIENT_MAX_STORAGE_CELLS];
    uint32_t n = 99;
    CHECK(t.read(got, &n) && n == 0);
    const KilnItemsClientStorageCell a[2] = {C(cell(10, 1), 111, 14), C(cell(10, 2), 111, 15)};
    const KilnItemsClientStorageCell b[1] = {C(cell(20, 7), 222, 14)};
    t.write(a, 2);
    CHECK(t.read(got, &n) && n == 2 && got[0].item == 111 && got[1].equipment_slot == 15);
    t.write(b, 1);
    CHECK(t.read(got, &n) && n == 1 && got[0].item == 222 && got[1].item == 0);  // the tail is cleared
    t.write(nullptr, 0);
    CHECK(t.read(got, &n) && n == 0 && got[0].item == 0);
    t.write(a, 2);  // the readers below start from a whole write
    // a writer and three readers: every consistent read is one whole write (all 111 with 2 cells, or all 222 with 1)
    std::atomic<bool> stop{false};
    std::atomic<int> torn{0}, reads{0}, ready{0};
    std::vector<std::thread> readers;
    for (int r = 0; r < 3; ++r)
        readers.emplace_back([&] {
            KilnItemsClientStorageCell c[KILN_ITEMS_CLIENT_MAX_STORAGE_CELLS];
            uint32_t k = 0;
            ready.fetch_add(1);
            while (!stop.load()) {
                if (!t.read(c, &k)) continue;
                reads.fetch_add(1);
                const bool whole_a = k == 2 && c[0].item == 111 && c[1].item == 111 && c[2].item == 0;
                const bool whole_b = k == 1 && c[0].item == 222 && c[1].item == 0;
                if (!whole_a && !whole_b) torn.fetch_add(1);
            }
        });
    // On a loaded machine 20000 writes can be over before a reader gets a core: start with all three running, and write
    // on until they have read under the writer (at most 30 s).
    while (ready.load() < 3) std::this_thread::yield();
    const int before = reads.load();
    const auto give_up = std::chrono::steady_clock::now() + std::chrono::seconds(30);
    for (int i = 0; i < 20000 || (reads.load() - before < 100 && std::chrono::steady_clock::now() < give_up); ++i)
        t.write(i & 1 ? b : a, i & 1 ? 1 : 2);
    const int during = reads.load() - before;
    stop.store(true);
    for (auto& r : readers) r.join();
    CHECK(torn.load() == 0);
    CHECK(during >= 100);
}

int main() {
    layout();
    argument_check();
    filling();
    layouts();
    table_threads();
    std::printf("storage_ammo_test: %d checks, %d failed\n", g_checks, g_failed);
    return g_failed ? 1 : 0;
}
