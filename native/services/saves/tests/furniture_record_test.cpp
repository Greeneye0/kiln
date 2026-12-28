// SPDX-License-Identifier: MIT
// Furniture that holds items, in the game's save records: bytes in, bytes out. The records here are built the way the
// game's chest writer and its file reader lay them out; the game itself is a small stand-in that fails loudly where the
// real one would write into another part's record.
#include "../furniture_record.h"
#include <cstdio>
#include <deque>
#include <map>
#include <string>
#include <vector>

using namespace ksaves::furniture;

namespace {
int g_ok = 0, g_bad = 0;
void check(bool ok, const std::string& what) {
    ok ? ++g_ok : ++g_bad;
    if (!ok) std::fprintf(stderr, "FAIL %s\n", what.c_str());
}

constexpr Layout kAt{.chest_family = 3, .size = 0x88, .used_item = 0x48, .used_item_set = 0x4c, .name = 0x38, .name_set = 0x40, .template_ref = 0x56, .w_chain = 0x58,
                     .w_page_next = 8, .w_page_stacks = 0x1d0, .r_pages = 0x58, .stack_size = 0x38, .stack_slot = 4};

Guid guid(uint8_t n) { Guid g; g.fill(n); return g; }

// the game's boxes by size; the order says nothing
const std::vector<Box> kBoxes{{guid(56), 1056, 56}, {guid(16), 1016, 16}, {guid(24), 1024, 24}, {guid(72), 1072, 72}, {guid(32), 1032, 32}, {guid(40), 1040, 40}};
constexpr uint32_t kCabinetItem = 0xCAB1E7u, kBoxItem = 0xB0C5u;
const Guid kCabinet = guid(0xCA);

struct Stack { uint8_t slot; uint32_t item; uint16_t count; };

// what the chest's writer builds: a record with one page of the chain per page of the inventory
struct Written {
    std::vector<uint8_t> record = std::vector<uint8_t>(0x88, 0xEE);
    std::deque<std::vector<uint8_t>> pages;
    Written(uint32_t page_count, const std::vector<Stack>& stacks, uint32_t used_item, uint64_t name = 0) {
        auto* r = record.data();
        store<uint8_t>(r, kAt.used_item_set, used_item != 0);
        if (used_item) store<uint32_t>(r, kAt.used_item, used_item);
        store<uint8_t>(r, kAt.name_set, name != 0);
        if (name) store<uint64_t>(r, kAt.name, name);
        store<uint16_t>(r, kAt.template_ref, 77);  // the cabinet's own place
        for (uint32_t p = 0; p < page_count; ++p) {
            pages.emplace_back(0x1d8, uint8_t{0xEE});  // nothing cleared that the game doesn't clear: the last page's "next" is rubbish
            uint8_t n = 0;
            for (const auto& s : stacks) n += s.slot / 8 == p;
            store<uint8_t>(pages.back().data(), kAt.w_page_stacks, n);
        }
        for (uint32_t p = 0; p + 1 < page_count; ++p) store<const uint8_t*>(pages[p].data(), kAt.w_page_next, pages[p + 1].data());
        store<const uint8_t*>(r, kAt.w_chain, page_count ? pages.front().data() : nullptr);
        store<const uint8_t*>(r, kAt.w_chain + 8, page_count ? pages.back().data() : nullptr);
        store<uint64_t>(r, kAt.w_chain + 16, page_count);
    }
};

// what the file's reader hands on: one record and the file's list of stacks, other boxes' stacks before and behind
struct Read {
    std::vector<uint8_t> record = std::vector<uint8_t>(0x88, 0xEE);
    std::vector<uint8_t> list;
    Read(uint32_t page_count, const std::vector<Stack>& stacks, uint32_t used_item) {
        auto* r = record.data();
        store<uint8_t>(r, kAt.used_item_set, used_item != 0);
        store<uint32_t>(r, kAt.used_item, used_item);
        const auto add = [&](const Stack& s) {
            const auto at = static_cast<uint32_t>(list.size());
            list.resize(at + kAt.stack_size, 0);
            store<uint16_t>(list.data(), at, s.count);
            store<uint8_t>(list.data(), at + kAt.stack_slot, s.slot);
            store<uint32_t>(list.data(), at + 8, s.item);
        };
        for (int i = 0; i < 3; ++i) add({127, 9, 9});
        store<uint8_t>(r, kAt.r_pages, static_cast<uint8_t>(page_count));
        store<uint32_t>(r, kAt.r_pages + 4, 3);
        store<uint32_t>(r, kAt.r_pages + 8, static_cast<uint32_t>(stacks.size()));
        for (const auto& s : stacks) add(s);
        add({126, 9, 9});
    }
};

std::vector<Stack> every_slot(uint32_t slots) {
    std::vector<Stack> v;
    for (uint32_t s = 0; s < slots; ++s) v.push_back({static_cast<uint8_t>(s), 1000 + s, static_cast<uint16_t>(s + 1)});
    return v;
}

std::vector<Piece> cabinet(uint8_t slots) { return {{0x111, guid(1), 8}, {kCabinetItem, kCabinet, slots}, {0x222, guid(2), 128}}; }

// ---- a filled piece becomes a box ----

void writing() {
    const std::map<uint32_t, uint16_t> wanted{{8, 1016}, {16, 1016}, {24, 1024}, {32, 1032}, {40, 1040}, {48, 1056}, {56, 1056}, {64, 1072}, {72, 1072},
                                              {80, 1072}, {120, 1072}, {128, 1072}};
    for (const auto& [slots, place] : wanted) {
        const auto n = std::to_string(slots) + " slots: ";
        Written w(slots / 8, every_slot(slots), kCabinetItem);
        const auto c = contents(w.record.data(), kAt);
        check(c && c->pages == slots / 8 && c->stacks == slots && c->needs_box({}), n + "every page and stack is counted");
        auto before = w.record;
        check(write_as_box(w.record.data(), kAt, kBoxes, c ? c->pages : 0), n + "there is a box");
        check(load<uint16_t>(w.record.data(), kAt.template_ref) == place, n + "the smallest box with room, or the largest");
        store<uint16_t>(before.data(), kAt.template_ref, place);
        check(before == w.record, n + "nothing but the template changes: the item, the place, the name and the pages stay");
    }
    {
        Written w(3, {}, kCabinetItem);
        const auto c = contents(w.record.data(), kAt);
        check(c && c->pages == 3 && !c->needs_box({}), "an empty piece needs no box");
        Written named(3, {}, kCabinetItem, 0x7A9);
        check(contents(named.record.data(), kAt)->needs_box({}), "an empty piece a player gave a name does: its own writer keeps no name");
        const std::vector<uint64_t> titles{5, 0x7A9, 0x7AA};
        check(!contents(named.record.data(), kAt)->needs_box(titles), "a name its mod gave it does not: it gets it again");
        Written filled(3, {{0, 1, 1}}, kCabinetItem, 0x7A9);
        check(contents(filled.record.data(), kAt)->needs_box(titles), "with something in it, whatever its name");
        Written none(0, {}, kCabinetItem);
        check(contents(none.record.data(), kAt)->pages == 0, "a piece whose pages aren't made yet");
        Written one(1, {{7, 5, 1}}, 0);
        check(contents(one.record.data(), kAt)->needs_box({}) && write_as_box(one.record.data(), kAt, kBoxes, 1),
              "without a UsedItem the items still go into a box: it stays a chest then");
    }
    {
        Written w(2, every_slot(16), kCabinetItem);
        const auto before = w.record;
        const std::vector<Box> absent{{guid(16), 0, 16}, {guid(24), 0, 24}};
        check(!write_as_box(w.record.data(), kAt, absent, 2) && w.record == before, "no box in this world: said, and nothing touched");
        const std::vector<Box> some{{guid(16), 0, 16}, {guid(24), 1024, 24}};
        check(write_as_box(w.record.data(), kAt, some, 2) && load<uint16_t>(w.record.data(), kAt.template_ref) == 1024, "a box that isn't there is passed over");
    }
    // a chain the game doesn't make is never read on
    const auto bad = [](auto change) { Written w(3, every_slot(24), kCabinetItem); change(w); return !contents(w.record.data(), kAt); };
    check(bad([](Written& w) { store<uint64_t>(w.record.data(), kAt.w_chain + 16, 17); }), "more pages than an inventory has");
    check(bad([](Written& w) { store<uint64_t>(w.record.data(), kAt.w_chain + 16, 2); }), "a count that ends before the last page");
    check(bad([](Written& w) { store<const uint8_t*>(w.pages[0].data(), kAt.w_page_next, nullptr); }), "a chain that breaks off");
    check(bad([](Written& w) { store<uint8_t>(w.pages[1].data(), kAt.w_page_stacks, 9); }), "a page with more than 8 stacks");
}

// ---- a box becomes the piece again ----

void reading() {
    const auto back = [](const Read& r, const Guid& stored, const std::vector<Piece>& pieces) {
        return comes_back(r.record.data(), kAt, stored, kBoxes, pieces, r.list);
    };
    for (const auto& b : kBoxes) {
        const auto n = "box of " + std::to_string(b.slots) + ": ";
        const auto pieces = cabinet(b.slots);
        Read r(b.slots / 8u, every_slot(b.slots), kCabinetItem);
        const auto was = r.record;
        const auto got = back(r, b.guid, pieces);
        check(got && got->piece->guid == kCabinet && got->pages == b.slots / 8 && got->slots == b.slots, n + "the cabinet with all its pages");
        // the game's own box, placed by its own item, and one without an item
        Read own(b.slots / 8u, every_slot(b.slots), kBoxItem), scenery(b.slots / 8u, every_slot(b.slots), 0);
        const auto own_was = own.record, scenery_was = scenery.record;
        check(!back(own, b.guid, pieces) && own.record == own_was, n + "one the game placed as a box stays one");
        check(!back(scenery, b.guid, pieces) && scenery.record == scenery_was, n + "one without a UsedItem stays one");
        check(!back(r, b.guid, {}) && r.record == was, n + "without the mod's block it stays a box");
    }
    {
        Read r(2, every_slot(16), kCabinetItem);
        check(!back(r, guid(99), cabinet(16)), "a chest that isn't one of the boxes is left alone, whatever placed it");
        store<uint32_t>(r.record.data(), kAt.used_item, 0);
        check(!back(r, guid(16), {{0, kCabinet, 16}}), "item 0 is no item");
        check(!back(Read(2, {}, kCabinetItem), guid(16), cabinet(0)), "a piece that holds nothing");
        check(!back(Read(2, {}, kCabinetItem), guid(16), cabinet(200)), "more slots than an inventory has");
    }
    // 48 slots: saved as the 56 box; run without the mod the game gives that box its 7th page
    const auto pages = [&](uint32_t saved, uint8_t slots, const std::vector<Stack>& s) { return back(Read(saved, s, kCabinetItem), guid(56), cabinet(slots)); };
    auto b = pages(7, 48, every_slot(48));
    check(b && b->pages == 6 && b->slots == 48, "an empty page of the box goes again");
    b = pages(7, 48, {{0, 5, 1}, {55, 6, 2}});
    check(b && b->pages == 7 && b->slots == 56, "a page a player put something in stays, and the piece has that many slots");
    b = pages(16, 48, {{3, 5, 1}});
    check(b && b->pages == 6 && b->slots == 48, "the 16 pages the game makes of a box with too many");
    b = pages(1, 48, {{3, 5, 1}});
    check(b && b->pages == 1 && b->slots == 48, "fewer pages than the piece holds: the game adds the rest");
    b = pages(6, 24, {{40, 5, 1}});
    check(b && b->pages == 6 && b->slots == 48, "the mod's next version holds less: what is in the way stays");
    b = pages(2, 48, {{47, 5, 1}});
    check(b && b->pages == 6 && b->slots == 48, "a stack past the pages the record names gets its page");
    b = pages(15, 120, every_slot(120));
    check(b && b->pages == 15 && b->slots == 120, "120 slots");
    b = pages(1, 5, {{0, 5, 1}});
    check(b && b->pages == 1 && b->slots == 8, "slots go by eights");
    b = pages(7, 48, {});
    check(b && b->pages == 6 && b->slots == 48, "a box emptied without the mod");
    {
        Read r(7, every_slot(48), kCabinetItem);
        auto want = r.record;
        set_pages(r.record.data(), kAt, 6);
        want[kAt.r_pages] = 6;
        check(r.record == want, "only the number of pages changes");
    }
    // what can't be read stays the game's
    check(!pages(17, 48, {}), "17 pages");
    check(!pages(16, 48, {{7, 5, 1}, {7, 6, 2}}), "two stacks cannot occupy one slot");
    check(!pages(16, 48, std::vector<Stack>(129)), "more entries than any piece can hold");
    b = pages(16, 8, {{127, 5, 1}});
    check(b && b->slots == 128 && b->pages == 16, "the last occupied slot survives a shrink to eight");
    check(!pages(7, 48, {{128, 5, 1}}), "a slot no inventory has");
    {
        Read r(7, every_slot(48), kCabinetItem);
        store<uint32_t>(r.record.data(), kAt.r_pages + 8, 60);
        check(!back(r, guid(56), cabinet(48)), "more stacks than the file has");
        store<uint32_t>(r.record.data(), kAt.r_pages + 8, 0xFFFFFFFFu);
        store<uint32_t>(r.record.data(), kAt.r_pages + 4, 0xFFFFFFFFu);
        check(!back(r, guid(56), cabinet(48)), "numbers that would wrap around");
    }
}

// ---- one piece over many saves ----

// Stands for the game: one record a piece, in the part of its family. A writer that finds a record takes it as its own.
struct Game {
    std::vector<Stack> holds;
    uint32_t page_count = 6;
    bool room = true;  // it has an inventory at all
    bool chest_refuses = false, in_base = true, changed = true, box_done = false, broken = false, logged = false;
    struct Record { uint8_t family; std::vector<Stack> stacks; uint16_t place; };
    std::optional<Record> record;
    int drops = 0;

    std::optional<uint8_t> saved() const { return record ? std::optional(record->family) : std::nullopt; }
    bool due() const { return changed; }
    bool has_room() const { return room; }
    bool can_remove(uint8_t family) const { return family > 0 && family <= 14; }
    void drop() { record.reset(); ++drops; }
    int write(uint8_t family) {
        box_done = false;
        if (record && record->family != family) { broken = true; return 1; }  // the real one writes past the record here
        if (record && !changed) return 0;
        logged |= family == kAt.chest_family && !room;  // "a container without an inventory" in the game's log
        if (!in_base) { record.reset(); return 0; }
        if (family != kAt.chest_family) { record = Record{family, {}, 77}; return 0; }
        if (chest_refuses) { record.reset(); return 0x15; }
        Written w(page_count, holds, kCabinetItem);
        const auto c = contents(w.record.data(), kAt);
        box_done = c && c->needs_box({}) && write_as_box(w.record.data(), kAt, kBoxes, c->pages);
        record = Record{family, holds, load<uint16_t>(w.record.data(), kAt.template_ref)};
        return 0;
    }
    bool boxed(int r) const { return r == 0 && box_done; }

    // one save; what is in the file afterwards
    void save(uint8_t own, bool touched = true) {
        changed = touched || !record;
        (void)write_piece(*this, own, kAt.chest_family);
        changed = false;
    }
};

void saving() {
    for (const uint8_t own : {uint8_t{9}, uint8_t{11}}) {  // Prop, Switch
        const auto n = "family " + std::to_string(own) + ": ";
        Game g;
        g.save(own);
        check(g.record && g.record->family == own && g.record->place == 77, n + "empty: saved as what it is");
        g.holds = every_slot(48);
        g.save(own);
        check(g.record && g.record->family == kAt.chest_family && g.record->stacks.size() == 48 && g.record->place == 1056, n + "filled: one box with everything");
        const int drops = g.drops;
        g.save(own, false);
        check(g.record && g.record->family == kAt.chest_family && g.drops == drops, n + "nothing changed: nothing is written again");
        g.holds.pop_back();
        g.save(own);
        check(g.record && g.record->stacks.size() == 47 && g.drops == drops, n + "one stack less: the same record written again");
        g.holds.clear();
        g.save(own);
        check(g.record && g.record->family == own && g.record->stacks.empty(), n + "emptied: what it is again, and the box is gone");
        g.save(own, false);
        check(g.record && g.record->family == own, n + "and stays that");
        g.holds = every_slot(8);
        g.save(own);
        check(g.record && g.record->family == kAt.chest_family && g.record->stacks.size() == 8, n + "filled again");
        g.chest_refuses = true;
        g.changed = true;
        check(write_piece(g, own, kAt.chest_family) == 0x15 && !g.record, n + "a failed chest write is never turned into a successful empty prop");
        g.chest_refuses = false;
        g.save(own);
        check(g.record && g.record->family == kAt.chest_family, n + "and as a box when it takes it again");
        g.in_base = false;
        g.save(own);
        check(!g.record, n + "outside a base the game saves nothing, as for its own chests");
        g.in_base = true;
        g.save(own);
        g.room = false;
        g.holds.clear();
        g.save(own);
        check(g.record && g.record->family == own, n + "its inventory is taken off again: saved as what it is, the box is gone");
        g.save(own);
        check(g.record && g.record->family == own, n + "one that never got an inventory: the game's own writer alone");
        check(!g.logged, n + "the chest's writer never sees a piece without an inventory");
        check(!g.broken, n + "no writer ever met another part's record");
    }
}
}  // namespace

int main() {
    writing();
    reading();
    saving();
    std::printf("furniture records: %d checks, %d failed\n", g_ok + g_bad, g_bad);
    return g_bad ? 1 : 0;
}
