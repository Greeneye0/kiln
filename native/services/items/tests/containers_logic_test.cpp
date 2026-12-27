// SPDX-License-Identifier: MIT
// Host test of the containers' item filters (containers_logic.h) and of the entity template read (entity_template.h). No Wine,
// no game: containers_logic_test.sh.
#include "../containers_logic.h"
#include "../entity_template.h"

#include <cstdio>
#include <vector>

using namespace kitems;
using namespace kitems::containers;

int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "ok  " : "FAIL", what);
    failures += !ok;
}

constexpr uint32_t PET = 40, HAY = 41, WOOD = 10, SWORD = 7;

FilterRef filter(std::vector<uint32_t> v) { return make_filter(v.data(), static_cast<uint32_t>(v.size())); }
Stack st(uint32_t page, uint32_t k, uint32_t item, uint32_t n) { return {KILN_SLOT_ID(page, k), item, n, 0}; }

void filters() {
    const auto f = filter({HAY, PET, 0, HAY});
    check(f->items.size() == 2 && f->takes(PET) && f->takes(HAY) && !f->takes(WOOD) && !f->takes(0), "a filter is a sorted list without doubles or item 0");
    check(!filter({})->takes(WOOD), "an empty list takes nothing");
    Table t;
    Guid16 a, b;
    a.b[0] = 1, b.b[15] = 1;
    check(t.empty() && !t.kind(a) && !t.placed(5), "no filter: nothing found");
    t.templates[a] = f;
    t.entities[5] = filter({WOOD});
    check(t.kind(a) == f.get() && !t.kind(b) && t.placed(5)->takes(WOOD) && !t.placed(6), "filters by kind and by placed container");
}

void transfers() {
    const auto pets = filter({PET, HAY});
    bool back = true;
    const Stack none = st(2, 0, 0, 0);
    check(refused_item(st(1, 0, WOOD, 9), none, true, nullptr, pets.get(), false, &back) == WOOD && !back, "wood into the pet chest: refused");
    check(!refused_item(st(1, 0, PET, 9), none, true, nullptr, pets.get(), false, &back), "pet food into it: runs");
    check(!refused_item(st(2, 0, WOOD, 9), st(1, 0, 0, 0), true, pets.get(), nullptr, false, &back), "wood already inside: comes out");
    check(refused_item(st(2, 0, PET, 9), st(1, 3, WOOD, 5), true, pets.get(), nullptr, false, &back) == WOOD && back,
          "pet food dragged out onto wood: the wood would go in, refused");
    check(!refused_item(st(2, 0, PET, 9), st(1, 3, WOOD, 5), false, pets.get(), nullptr, false, &back), "half of it onto wood swaps nothing: the game answers");
    check(!refused_item(st(2, 0, PET, 9), st(1, 3, HAY, 5), true, pets.get(), nullptr, false, &back), "a swap of two it takes: runs");
    check(refused_item(st(1, 3, WOOD, 5), st(2, 0, PET, 9), true, nullptr, pets.get(), false, &back) == WOOD && !back, "wood dropped onto pet food: refused");
    check(!refused_item(st(2, 0, WOOD, 5), st(2, 1, PET, 9), true, pets.get(), pets.get(), true, &back), "inside the chest everything moves");
    auto old_sword = st(2, 0, SWORD, 1), other_sword = st(1, 3, SWORD, 1);
    old_sword.pide = 501;
    other_sword.pide = 502;
    check(refused_item(old_sword, other_sword, true, pets.get(), nullptr, false, &back) == SWORD && back,
          "two swords with the same item id but different item entities would swap");
    check(!refused_item(old_sword, other_sword, false, pets.get(), nullptr, false, &back),
          "an amount transfer never swaps item entities");
    check(!refused_item(st(2, 0, WOOD, 5), st(1, 3, WOOD, 11), true, pets.get(), nullptr, false, &back),
          "merging a stack out of the chest puts nothing back into it");
    check(!refused_item(st(1, 0, WOOD, 0), none, true, nullptr, pets.get(), false, &back), "an empty source: the game answers");
}

void whole() {
    const auto pets = filter({PET});
    std::vector<Page> bag(2);
    bag[0].entity = 1, bag[1].entity = 2;
    for (uint32_t p = 0; p < 2; ++p)
        for (uint32_t k = 0; k < 8; ++k) bag[p].s[k] = st(p + 1, k, 0, 0);
    bag[0].s[0] = st(1, 0, WOOD, 20);
    bag[0].s[1] = st(1, 1, PET, 3);
    bag[0].s[2] = st(1, 2, SWORD, 1);
    bag[0].s[3] = st(1, 3, WOOD, 1);
    bag[1].s[0] = st(2, 0, HAY, 4);  // an action bar
    auto bags = [](size_t p) { return p == 0; };
    Verdict v;
    uint32_t kinds = 0;
    check(keep_refused(*pets, bag.data(), 2, bags, [](uint32_t) { return true; }, &v, &kinds) == WOOD && kinds == 2 && v.keep_count == 4,
          "move all: every stack it does not take stays, two kinds are told");
    Verdict q;
    check(keep_refused(*pets, bag.data(), 2, bags, [](uint32_t i) { return i == SWORD; }, &q, &kinds) == SWORD && kinds == 1 && q.keep_count == 4,
          "quick stack: told is only what the container already holds");
    Verdict n;
    check(!keep_refused(*pets, bag.data(), 2, bags, [](uint32_t) { return false; }, &n, &kinds) && kinds == 0 && n.keep_count == 4,
          "quick stack of nothing it holds: nothing to tell");
    Verdict r;
    keep_slot(&r, KILN_SLOT_ID(1, 0));
    check(keep_refused(*pets, bag.data(), 2, bags, [](uint32_t) { return true; }, &r, &kinds) == SWORD && kinds == 2 && r.keep_count == 4,
          "a stack a rule keeps already is kept once and is not the first one told");
}

void refusals() {
    std::vector<Refusal> rows;
    add_refusal(rows, {9, 1, WOOD, 1, 100});
    add_refusal(rows, {9, 1, WOOD, 1, 100});
    check(rows.size() == 1 && rows[0].kinds == 1, "the same item in the same try is one row");
    add_refusal(rows, {9, 1, HAY, 1, 100});
    check(rows.size() == 1 && rows[0].item == WOOD && rows[0].kinds == 2, "another item in the same try joins it");
    add_refusal(rows, {9, 1, WOOD, 1, 101});
    add_refusal(rows, {9, 2, WOOD, 1, 101});
    add_refusal(rows, {8, 2, WOOD, 1, 101});
    check(rows.size() == 4, "another step, player or container is another row");
    for (uint32_t i = 0; i < 1000; ++i) add_refusal(rows, {i + 100, 2, WOOD, 1, 102});
    check(rows.size() == kMaxRefusals, "the queue has an end");
}

void templates() {
    // a storage as the game lays it out: an open-addressed map of entity -> record
    struct Rec { uint64_t pad; uint32_t id; uint32_t pad2; uintptr_t info; } rec[3]{};
    uint64_t bits[1]{};
    uint32_t keys[8]{};
    const Rec* recs[8]{};
    struct Storage { uint64_t head, map; const uint64_t* bits; const uint32_t* keys; uint32_t count, pad; uint64_t cap; const Rec* const* recs; } s{0, 0, bits, keys, 3, 0, 8, recs};
    const EntityMapLayout l{8, offsetof(Storage, cap), offsetof(Storage, recs), offsetof(Rec, id), offsetof(Rec, info), 8, 16, 24};
    check(l.sane() && !EntityMapLayout{}.sane(), "a layout is checked");
    const uint32_t ids[3] = {5, 6, 0x10005};
    for (int i = 0; i < 3; ++i) {
        rec[i].id = ids[i], rec[i].info = 0x1000u + static_cast<uintptr_t>(i);
        uint64_t at = entity_id_hash(ids[i]) & 7;
        while (bits[0] >> at & 1) at = (at + 1) & 7;
        bits[0] |= 1ull << at, keys[at] = ids[i], recs[at] = &rec[i];
    }
    const auto p = reinterpret_cast<uintptr_t>(&s);
    check(entity_template_info(l, p, 5) == 0x1000 && entity_template_info(l, p, 6) == 0x1001 && entity_template_info(l, p, 0x10005) == 0x1002,
          "each entity's own template");
    check(!entity_template_info(l, p, 7) && !entity_template_info(l, p, 0) && !entity_template_info(l, 0, 5), "no such entity: none");
    rec[0].id = 99;
    check(!entity_template_info(l, p, 5), "a record of another entity: none");
}

int main() {
    filters();
    transfers();
    whole();
    refusals();
    templates();
    std::printf("containers logic test: %d failure(s)\n", failures);
    return failures != 0;
}
