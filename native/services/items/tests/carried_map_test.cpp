// SPDX-License-Identifier: MIT
// Carried pairs' pure part (carried_map.h) on the host, no Wine, no game: where a converter wrote or read a record, from
// its address alone, and the capture's and the join's reconciliation with the character's records. What it proves: the
// rules storage.cpp applies to what it observes. What it cannot prove: that the game's converters are reached the way
// docs/re/player-storage.md "Carried pairs" reads them (carried_sigdb_test.py checks that statically on both builds; a
// real capture and join need the server lab).
#include "../carried_map.h"
#include <cstdio>
#include <cstdlib>

using namespace kitems::storage;
using namespace kitems::storage::carried;

static int failures = 0;
#define CHECK(cond)                                                                                                    \
    do {                                                                                                               \
        if (!(cond)) {                                                                                                 \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);                                                \
            ++failures;                                                                                                \
        }                                                                                                              \
    } while (0)

static Layout layout() {
    Layout l{};
    std::array<int64_t, 8> v{0x1a68, 0x1aa4, 0x1a68 + 15 * 0x3c, 0x1e28, 0x1e38, 0x1e44, 0x1e50, 56};
    std::string why;
    if (!derive_layout(v, &l, &why))
        std::abort();
    return l;
}
static Record rec(uint8_t slot, uint32_t item, uint16_t count = 1, uint8_t level = 0) {
    Record r;
    r.slot = slot;
    r.item = item;
    r.count = count;
    if (level) {
        r.present[0] = true;
        r.options[0] = {level};
    }
    return r;
}
static Seen seen(Where w, uint32_t index, uint32_t entity, const Record& r, bool ok = true) {
    Seen s;
    s.spot = {w, index};
    s.ok = ok;
    s.entity = entity;
    s.record = r;
    return s;
}
// A character: two worn items (ordinals 2 and 7), three main records (two identical swords), two backpack records.
static Inventory character() {
    Inventory inv;
    inv.equipment[2] = rec(0, 0x100, 1, 5);
    inv.equipment[7] = rec(1, 0x200, 1, 3);
    inv.refs[1] = 3;
    inv.main_pages = 5;
    inv.main = {rec(0, 0x300, 1, 4), rec(1, 0x300, 1, 4), rec(9, 0x400, 20)};
    inv.extra_pages = 1;
    inv.extra = {rec(2, 0x500), rec(3, 0x600, 1, 1)};
    return inv;
}
static std::vector<Seen> capture_of(const Inventory& inv) {
    std::vector<Seen> s;
    s.push_back(seen(Where::Worn, 2, 11, *inv.equipment[2]));
    s.push_back(seen(Where::Worn, 7, 12, *inv.equipment[7]));
    uint32_t i = 0;
    for (const auto& r : inv.main) {
        s.push_back(seen(Where::List, i, 21 + i, r)); // entities 21, 22, 23
        ++i;
    }
    for (const auto& r : inv.extra) {
        s.push_back(seen(Where::List, i, 31 + i, r)); // entities 34, 35
        ++i;
    }
    s[4].entity = 0; // the stack of 20 has no item entity
    return s;
}

static void spots() {
    const auto l = layout();
    const uintptr_t c = 0x10000, list = 0x90000;
    CHECK(capture_spot(l, c, list, 5, c + 0x1a68).where == Where::Worn);
    auto w = capture_spot(l, c, list, 5, c + 0x1a68 + 15 * 0x3c);
    CHECK(w.where == Where::Worn && w.index == 15);
    CHECK(capture_spot(l, c, list, 5, c + 0x1a68 + 16 * 0x3c).where == Where::Outside); // past the last optional
    CHECK(capture_spot(l, c, list, 5, c + 0x1a68 + 8).where == Where::Outside);         // not an element start
    auto e = capture_spot(l, c, list, 5, list + 4 * 56);
    CHECK(e.where == Where::List && e.index == 4);
    CHECK(capture_spot(l, c, list, 5, list + 5 * 56).where == Where::Outside); // past the list's length
    CHECK(capture_spot(l, c, list, 5, list + 57).where == Where::Outside);
    CHECK(capture_spot(l, c, 0, 0, list).where == Where::Outside);
    CHECK(capture_spot(l, 0, list, 5, list).where == Where::Outside);
    // the page walker grows the list before each conversion: a spot is taken against the list as it is at that call
    const uintptr_t grown = 0xa0000;
    auto before = capture_spot(l, c, list, 2, list + 1 * 56);
    auto after = capture_spot(l, c, grown, 3, grown + 2 * 56);
    CHECK(before.where == Where::List && before.index == 1 && after.where == Where::List && after.index == 2);
    // a join: the read list by address, anything else is the worn records' temporary list
    auto j = join_spot(l, list, 5, list + 2 * 56);
    CHECK(j.where == Where::List && j.index == 2);
    CHECK(join_spot(l, list, 5, 0x5000).where == Where::Temp);
    CHECK(join_spot(l, list, 5, 0).where == Where::Outside);
}

static void capture_complete() {
    const auto inv = character();
    auto m = reconcile_capture(inv, capture_of(inv), false);
    CHECK(m.flags == KIS_MAP_COMPLETE && m.reason == 0);
    CHECK(m.pairs.size() == 7);
    CHECK(m.pairs[0].place == KIS_PLACE_WORN && m.pairs[0].index == 2 && m.pairs[0].entity == 11 && m.pairs[0].item == 0x100);
    CHECK(m.pairs[1].place == KIS_PLACE_WORN && m.pairs[1].index == 7 && m.pairs[1].entity == 12);
    // the twins keep their own entity by position, not by content
    CHECK(m.pairs[2].place == KIS_PLACE_MAIN && m.pairs[2].index == 0 && m.pairs[2].entity == 21);
    CHECK(m.pairs[3].place == KIS_PLACE_MAIN && m.pairs[3].index == 1 && m.pairs[3].entity == 22);
    CHECK(m.pairs[2].item == m.pairs[3].item && m.pairs[2].record != m.pairs[3].record); // the slot byte differs
    CHECK(m.pairs[4].place == KIS_PLACE_MAIN && m.pairs[4].index == 2 && m.pairs[4].entity == 0 && m.pairs[4].count == 20);
    CHECK(m.pairs[5].place == KIS_PLACE_EXTRA && m.pairs[5].index == 0 && m.pairs[5].entity == 34);
    CHECK(m.pairs[6].place == KIS_PLACE_EXTRA && m.pairs[6].index == 1 && m.pairs[6].entity == 35);
    for (const auto& p : m.pairs)
        CHECK(p.size == sizeof(KilnCarriedPair) && p.record != 0);
    // the reference slots convert nothing: the map is complete without them
    auto no_backpack = inv;
    no_backpack.extra.clear();
    no_backpack.extra_pages = 0;
    auto s = capture_of(inv);
    s.resize(5);
    auto nb = reconcile_capture(no_backpack, s, false);
    CHECK(nb.flags == KIS_MAP_COMPLETE && nb.pairs.size() == 5);
    // a character with nothing saved
    auto empty = reconcile_capture(Inventory{}, {}, false);
    CHECK(empty.flags == KIS_MAP_COMPLETE && empty.pairs.empty());
}

static void capture_refusals() {
    const auto inv = character();
    auto s = capture_of(inv);
    auto reused = s;
    reused[1].entity = reused[0].entity;
    CHECK(reconcile_capture(inv, reused, false).reason == KIS_MAP_REASON_DUPLICATE);
    auto missing = s;
    missing.erase(missing.begin() + 3);
    CHECK(reconcile_capture(inv, missing, false).reason == KIS_MAP_REASON_INCOMPLETE);
    auto missing_worn = s;
    missing_worn.erase(missing_worn.begin());
    CHECK(reconcile_capture(inv, missing_worn, false).reason == KIS_MAP_REASON_INCOMPLETE);
    auto twice = s;
    twice.push_back(s[2]);
    CHECK(reconcile_capture(inv, twice, false).reason == KIS_MAP_REASON_DUPLICATE);
    auto worn_twice = s;
    worn_twice.push_back(s[0]);
    CHECK(reconcile_capture(inv, worn_twice, false).reason == KIS_MAP_REASON_DUPLICATE);
    auto failed = s;
    failed[3].ok = false;
    CHECK(reconcile_capture(inv, failed, false).reason == KIS_MAP_REASON_FAILED);
    auto outside = s;
    outside[3].spot.where = Where::Outside;
    CHECK(reconcile_capture(inv, outside, false).reason == KIS_MAP_REASON_OUTSIDE);
    auto changed = s;
    changed[3].record.count = 2; // what the converter wrote is not what the capture saved there
    CHECK(reconcile_capture(inv, changed, false).reason == KIS_MAP_REASON_MISMATCH);
    auto shifted = s;
    std::swap(shifted[2].record, shifted[3].record); // twins whose positions do not match the saved order
    CHECK(reconcile_capture(inv, shifted, false).reason == KIS_MAP_REASON_MISMATCH);
    auto ghost = s;
    ghost.push_back(seen(Where::Worn, 9, 99, rec(0, 0x900))); // converted, not saved as worn
    CHECK(reconcile_capture(inv, ghost, false).reason == KIS_MAP_REASON_MISMATCH);
    auto beyond = s;
    beyond.push_back(seen(Where::List, 7, 99, rec(0, 0x900))); // past the saved list
    CHECK(reconcile_capture(inv, beyond, false).reason == KIS_MAP_REASON_MISMATCH);
    CHECK(reconcile_capture(inv, s, true).reason == KIS_MAP_REASON_OVERFLOW);
    for (const auto& m : {reconcile_capture(inv, missing, false), reconcile_capture(inv, s, true)})
        CHECK(m.flags == KIS_MAP_REFUSED && m.pairs.empty());
}

static std::vector<Seen> join_of(const Inventory& inv) {
    // the game builds item entities for records of items with one: here every record but the stack of 20
    std::vector<Seen> s;
    s.push_back(seen(Where::Temp, 0, 101, *inv.equipment[2]));
    s.push_back(seen(Where::Temp, 0, 102, *inv.equipment[7]));
    s.push_back(seen(Where::List, 0, 121, inv.main[0]));
    s.push_back(seen(Where::List, 1, 122, inv.main[1]));
    s.push_back(seen(Where::List, 3, 134, inv.extra[0]));
    s.push_back(seen(Where::List, 4, 135, inv.extra[1]));
    return s;
}

static void join_pairs() {
    const auto inv = character();
    auto m = reconcile_join(inv, join_of(inv), false, true);
    CHECK(m.flags == KIS_MAP_COMPLETE && m.pairs.size() == 6);
    CHECK(m.pairs[0].place == KIS_PLACE_WORN && m.pairs[0].index == 2 && m.pairs[0].entity == 101);
    CHECK(m.pairs[1].place == KIS_PLACE_WORN && m.pairs[1].index == 7 && m.pairs[1].entity == 102);
    CHECK(m.pairs[2].place == KIS_PLACE_MAIN && m.pairs[2].index == 0 && m.pairs[2].entity == 121);
    CHECK(m.pairs[3].place == KIS_PLACE_MAIN && m.pairs[3].index == 1 && m.pairs[3].entity == 122);
    CHECK(m.pairs[4].place == KIS_PLACE_EXTRA && m.pairs[4].index == 0 && m.pairs[4].entity == 134);
    CHECK(m.pairs[5].place == KIS_PLACE_EXTRA && m.pairs[5].index == 1 && m.pairs[5].entity == 135);
    // the same character saved in one world and read in the next: equal witness, equal record hashes place by place
    auto cap = reconcile_capture(inv, capture_of(inv), false);
    std::vector<uint8_t> a, b;
    CHECK(encode(inv, &a) && encode(character(), &b) && witness(a) == witness(b));
    auto find = [](const Map& map, uint32_t place, uint32_t index) -> const KilnCarriedPair* {
        for (const auto& p : map.pairs)
            if (p.place == place && p.index == index)
                return &p;
        return nullptr;
    };
    for (const auto& p : m.pairs) {
        auto c = find(cap, p.place, p.index);
        CHECK(c && c->record == p.record && c->item == p.item && c->entity != p.entity);
    }
    CHECK(!find(m, KIS_PLACE_MAIN, 2)); // no item entity, no conversion, no pair
}

static void join_refusals() {
    const auto inv = character();
    auto s = join_of(inv);
    auto reused = s;
    reused[1].entity = reused[0].entity;
    CHECK(reconcile_join(inv, reused, false, true).reason == KIS_MAP_REASON_DUPLICATE);
    CHECK(reconcile_join(inv, s, false, false).reason == KIS_MAP_REASON_NOT_APPLIED);
    CHECK(reconcile_join(inv, s, true, true).reason == KIS_MAP_REASON_OVERFLOW);
    auto none = s;
    none[2].entity = 0;
    CHECK(reconcile_join(inv, none, false, true).reason == KIS_MAP_REASON_FAILED);
    auto unread = s;
    unread[2].ok = false;
    CHECK(reconcile_join(inv, unread, false, true).reason == KIS_MAP_REASON_FAILED);
    auto stranger = s;
    stranger[0].record = rec(0, 0x999); // a temporary record no worn record equals
    CHECK(reconcile_join(inv, stranger, false, true).reason == KIS_MAP_REASON_OUTSIDE);
    auto off_list = s;
    off_list[2].spot.index = 9;
    CHECK(reconcile_join(inv, off_list, false, true).reason == KIS_MAP_REASON_OUTSIDE);
    auto changed = s;
    changed[2].record.count = 3;
    CHECK(reconcile_join(inv, changed, false, true).reason == KIS_MAP_REASON_MISMATCH);
    auto twice = s;
    twice.push_back(s[3]);
    CHECK(reconcile_join(inv, twice, false, true).reason == KIS_MAP_REASON_DUPLICATE);
    auto worn_twice = s;
    worn_twice.push_back(s[0]);
    CHECK(reconcile_join(inv, worn_twice, false, true).reason == KIS_MAP_REASON_DUPLICATE);
    auto outside = s;
    outside[1].spot.where = Where::Outside;
    CHECK(reconcile_join(inv, outside, false, true).reason == KIS_MAP_REASON_OUTSIDE);
    // two worn records the game could not tell apart: the pair is kept, marked, never used to attach
    auto same = inv;
    same.equipment[9] = same.equipment[2];
    auto amb = reconcile_join(same, s, false, true);
    CHECK(amb.flags == KIS_MAP_COMPLETE && (amb.pairs[0].flags & KIS_PAIR_AMBIGUOUS) && !(amb.pairs[1].flags & KIS_PAIR_AMBIGUOUS));
}

static void store() {
    Store st;
    Stored a;
    a.head.join = 4;
    a.pairs.resize(3);
    for (auto& p : a.pairs)
        p.size = sizeof p;
    st.put_capture(10, 2, a);
    st.put_capture(11, 3, a);
    Stored j;
    j.head.join = 7;
    j.pairs.resize(1);
    j.pairs[0].size = sizeof j.pairs[0];
    st.put_join(1, j);
    CHECK(st.find(KIS_CARRIED_CAPTURE, 10) && st.find(KIS_CARRIED_CAPTURE, 10)->head.tag == 2);
    CHECK(st.find(KIS_CARRIED_JOIN, 7) && !st.find(KIS_CARRIED_JOIN, 10) && !st.find(KIS_CARRIED_CAPTURE, 7) && !st.find(9, 7));
    st.keep_batches([](uint64_t tag) { return tag == 3; }); // batch 2 released
    CHECK(!st.find(KIS_CARRIED_CAPTURE, 10) && st.find(KIS_CARRIED_CAPTURE, 11) && st.captures() == 1);
    Stored next;
    next.head.join = 8;
    st.put_join(1, next); // the slot's next join replaces the old map
    CHECK(!st.find(KIS_CARRIED_JOIN, 7) && st.find(KIS_CARRIED_JOIN, 8));
    for (uint64_t i = 0; i < 300; ++i)
        st.put_capture(100 + i, 3, a);
    CHECK(st.captures() == 256 && !st.find(KIS_CARRIED_CAPTURE, 11));
    // the two-call copy-out
    KilnCarriedMap out{};
    out.size = sizeof out;
    CHECK(copy_out(*st.find(KIS_CARRIED_CAPTURE, 399), &out, nullptr, 0) == KILN_ERR_BUFFER_TOO_SMALL && out.pair_count == 3 &&
          out.size == sizeof out && out.kind == KIS_CARRIED_CAPTURE && out.seq == 399);
    KilnCarriedPair pairs[3]{};
    pairs[0].size = sizeof pairs[0];
    CHECK(copy_out(*st.find(KIS_CARRIED_CAPTURE, 399), &out, pairs, 3) == KILN_OK && pairs[2].size == sizeof pairs[2]);
    pairs[0].size = 8;
    CHECK(copy_out(*st.find(KIS_CARRIED_CAPTURE, 399), &out, pairs, 3) == KILN_ERR_INVALID_ARGUMENT);
    pairs[0].size = sizeof pairs[0] + 8; // a larger element: the array's stride is always v1's
    CHECK(copy_out(*st.find(KIS_CARRIED_CAPTURE, 399), &out, pairs, 3) == KILN_ERR_INVALID_ARGUMENT);
    out.size = sizeof out + 16; // a larger map struct: filled up to v1's size, and says so
    CHECK(copy_out(*st.find(KIS_CARRIED_CAPTURE, 399), &out, nullptr, 0) == KILN_ERR_BUFFER_TOO_SMALL && out.size == sizeof out);
    st.forget_join(1);
    CHECK(!st.find(KIS_CARRIED_JOIN, 8));
    st.clear();
    CHECK(st.captures() == 0);
}

int main() {
    static_assert(sizeof(KilnCarriedPair) == 40 && alignof(KilnCarriedPair) == 8);
    static_assert(sizeof(KilnCarriedMap) == 88 && alignof(KilnCarriedMap) == 8);
    spots();
    capture_complete();
    capture_refusals();
    join_pairs();
    join_refusals();
    store();
    if (failures) {
        std::printf("carried_map_test: %d failure(s)\n", failures);
        return 1;
    }
    std::printf("carried_map_test: ok\n");
    return 0;
}
